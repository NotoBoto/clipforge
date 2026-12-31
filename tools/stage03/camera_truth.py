"""PROBE-1: the right answers for a check, confirmed by the user, and the comparison of the search with them.

  C:\\dev\\clipforge-data\\tools\\worker-venv\\Scripts\\python.exe -X utf8 tools/stage03/camera_truth.py COMMAND [PART]

  make      truth.json -> cards.json and clips
  serve     the swipe page on http://127.0.0.1:8737, for check2 on 8738, this PC only; Ctrl+C to stop
  compare   PART/proposals.json of camera_probe.py against the truth, only when the user said "right" to every card

PART is "check" or "check2". Everything lies in app-dev/probe_camera/truth, for check2 in truth2.
truth.json is written by the session before the search is run:
  cards    [{"id", "box": [x, y, width, height] or null, "text", "frames": [[recording, second], ...]}]
           one card for one place; the frames are shown one after another
  layouts  [{"recording", "card", "ranges": [[from, to], ...]}]: where in the recording, seconds
"""

import argparse
import ctypes
import subprocess
import tempfile
from pathlib import Path

import camera_probe as probe

PLACES = {"check": (probe.OUT / "truth", probe.PORT), "check2": (probe.OUT / "truth2", probe.PORT + 1)}
SHOWN = 3  # seconds for every frame of a card
FORM = {"title": "Где окошко камеры", "group": "", "tap": True, "sides": True,
        "groups": [{"key": "answer", "title": "Всё так? (если нет, можно сначала написать, что не так, в «Другое»)", "need": True,
                    "options": [["wrong", "Не так"], ["right", "Верно"]]}]}


def make(folder, videos):
    if (folder / "answers.json").exists():
        raise SystemExit(f"there are answers already, the cards stay as they are: {folder}")
    (folder / "clips").mkdir(exist_ok=True)
    cards = []
    for card in probe.read(folder / "truth.json")["cards"]:
        with tempfile.TemporaryDirectory() as tmp:
            parts = [Path(tmp) / f"{n}.mp4" for n in range(len(card["frames"]))]
            for part, (recording, at) in zip(parts, card["frames"], strict=True):
                probe.card(probe.picture(videos[recording], at), card["box"], part)
            subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", *(a for part in parts for a in ("-i", str(part))),
                            "-filter_complex", f"concat=n={len(parts)},setpts=N*{SHOWN}/TB,tpad=stop_mode=clone:stop=1,fps=10,format=yuv420p",
                            "-c:v", "libx264", "-crf", "16", "-movflags", "+faststart", str(folder / "clips" / f"{card['id']}.mp4")], check=True)
        title = "Окошко камеры — в рамке. Справа оно крупно." if card["box"] else "Окошка нет."
        cards.append({"id": card["id"], "group": "Место", "video": True, "lines": [[title, card["text"]]]})
    probe.swipe.write_json(folder / "cards.json", cards)
    print(len(cards), "cards:", folder)


def compare(truth, proposals):
    """The counts of PROBE-1. A scene is one window of one recording, however many pictures are behind it.

    A wrong frame is a silent mistake too, unless the search named a doubtful side of it or asked in the same scene."""
    boxes = {c["id"]: c["box"] for c in truth["cards"]}
    counts = dict.fromkeys(("right", "wrong with a warning", "wrong without a warning", "asked", "missed without a question",
                            "a frame where there is no window", "the same window twice", "warnings on right frames"), 0)
    lines = []
    if {r["id"] for r in proposals} != {layout["recording"] for layout in truth["layouts"]}:
        raise SystemExit("the recordings of the search and of the truth are not the same")
    for r in proposals:
        layouts = [layout for layout in truth["layouts"] if layout["recording"] == r["id"]]

        def shows(kind, layout):  # shortcut: only the samples kept for the cards are known, a kind may be somewhere else too
            return any(a <= at <= b for at in kind["show"] for a, b in layout["ranges"])

        windows = [layout for layout in layouts if boxes[layout["card"]]]
        framed = [k for k in r["kinds"] if k["box"]]
        fits = {w["card"]: [k for k in framed if probe.same(k["box"], boxes[w["card"]])] for w in windows}
        away = [k for k in framed if not any(k in found for found in fits.values())]
        for w in windows:
            asked = [k for k in r["kinds"] if k["kind"] == "unsure" and shows(k, w)]
            wrong = [k for k in away if shows(k, w)]
            if fits[w["card"]]:
                said = "right"
                counts["warnings on right frames"] += any(k.get("doubt") for k in fits[w["card"]])
            elif wrong:
                said = "wrong with a warning" if asked or all(k.get("doubt") for k in wrong) else "wrong without a warning"
            else:
                said = "asked" if asked else "missed without a question"
            counts[said] += 1
            counts["the same window twice"] += max(0, len(fits[w["card"]]) - 1)
            doubt = said == "missed without a question" and any(k["kind"] == "unsure" for k in r["kinds"])
            named = [k["doubt"] for k in wrong or fits[w["card"]] if k.get("doubt")]
            lines.append(f"{r['id']}, {w['card']}: {said}" + (f", doubtful sides {named}" if named else "")
                         + (", but the search asked somewhere in this recording: look at it" if doubt else ""))
            if said == "right" and any(k["kind"] in ("face", "screen") and shows(k, w) for k in r["kinds"]):
                lines.append(f"{r['id']}, {w['card']}: look at it, on some frames the search said there is no window")
        extra = [k for k in away if not any(shows(k, w) for w in windows)]
        counts["a frame where there is no window"] += len(extra)
        lines += [f"{r['id']}, {k['kind']}: a frame where there is no window, " + ("with" if k.get("doubt") else "WITHOUT") + " a warning" for k in extra]
    silent = counts["wrong without a warning"] + counts["missed without a question"]
    total = sum(counts[k] for k in ("right", "wrong with a warning", "asked")) + silent
    return [f"scenes with a window {total}, silent mistakes {silent}: " + ", ".join(f"{k} {v}" for k, v in counts.items()), *lines]


def confirmed(cards, answers):
    left = [c["id"] for c in cards if answers.get(c["id"], {}).get("answer") != "right"]
    if left or not cards:
        raise SystemExit(f"the truth is not confirmed yet, cards without the answer \"right\": {left}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["make", "serve", "compare"])
    ap.add_argument("part", choices=["check", "check2"], nargs="?", default="check")
    a = ap.parse_args()
    cmd = a.cmd
    folder, port = PLACES[a.part]
    ctypes.windll.kernel32.SetPriorityClass(ctypes.c_void_p(-1), 0x4000)  # below normal; the programs started from here too
    if cmd == "make":
        make(folder, {r["id"]: r["video"] for r in probe.recordings(a.part)})
        return
    if cmd == "compare":
        truth = probe.read(folder / "truth.json")
        confirmed(truth["cards"], probe.read(folder / "answers.json", {}))
        print("\n".join(compare(truth, probe.read(probe.OUT / a.part / "proposals.json"))))
        return
    cards = probe.read(folder / "cards.json")
    probe.swipe.serve(port, FORM, lambda: cards, lambda: probe.read(folder / "answers.json", {}), lambda cid, answer: probe.save(folder, cid, answer),
                      lambda cid: folder / "clips" / f"{cid}.mp4")


if __name__ == "__main__":
    main()
