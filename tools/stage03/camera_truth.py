"""PROBE-1: the right answers for the part "check", confirmed by the user, and the comparison of the search with them.

  C:\\dev\\clipforge-data\\tools\\worker-venv\\Scripts\\python.exe -X utf8 tools/stage03/camera_truth.py COMMAND

  make      truth.json -> cards.json and clips
  serve     the swipe page on http://127.0.0.1:8737, this PC only; Ctrl+C to stop
  compare   check/proposals.json of camera_probe.py against the truth, only when the user said "right" to every card

Everything lies in app-dev/probe_camera/truth. truth.json is written by the session before the search is run:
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

OUT = probe.OUT / "truth"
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
    """The counts of PROBE-1. A scene is one window of one recording, however many pictures are behind it."""
    boxes = {c["id"]: c["box"] for c in truth["cards"]}
    counts = dict.fromkeys(("right", "not there", "asked", "silent", "a frame where there is no window", "the same window twice"), 0)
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
            said = ("right" if fits[w["card"]] else "not there" if any(shows(k, w) for k in away) else "asked" if asked else "silent")
            counts[said] += 1
            counts["the same window twice"] += max(0, len(fits[w["card"]]) - 1)
            doubt = said == "silent" and any(k["kind"] == "unsure" for k in r["kinds"])
            lines.append(f"{r['id']}, {w['card']}: {said}" + (", but the search asked somewhere in this recording: look at it" if doubt else ""))
            if said == "right" and any(k["kind"] in ("face", "screen") and shows(k, w) for k in r["kinds"]):
                lines.append(f"{r['id']}, {w['card']}: look at it, on some frames the search said there is no window")
        extra = [k for k in away if not any(shows(k, w) for w in windows)]
        counts["a frame where there is no window"] += len(extra)
        lines += [f"{r['id']}, {k['kind']}: a frame where there is no window" for k in extra]
    total = sum(counts[k] for k in ("right", "not there", "asked", "silent"))
    return [f"scenes with a window {total}: " + ", ".join(f"{k} {v}" for k, v in counts.items()), *lines]


def confirmed(cards, answers):
    left = [c["id"] for c in cards if answers.get(c["id"], {}).get("answer") != "right"]
    if left or not cards:
        raise SystemExit(f"the truth is not confirmed yet, cards without the answer \"right\": {left}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["make", "serve", "compare"])
    cmd = ap.parse_args().cmd
    ctypes.windll.kernel32.SetPriorityClass(ctypes.c_void_p(-1), 0x4000)  # below normal; the programs started from here too
    if cmd == "make":
        make(OUT, {r["id"]: r["video"] for r in probe.read(probe.OUT / "sets.json")["check"]})
        return
    if cmd == "compare":
        truth = probe.read(OUT / "truth.json")
        confirmed(truth["cards"], probe.read(OUT / "answers.json", {}))
        print("\n".join(compare(truth, probe.read(probe.OUT / "check" / "proposals.json"))))
        return
    cards = probe.read(OUT / "cards.json")
    probe.swipe.serve(probe.PORT, FORM, lambda: cards, lambda: probe.read(OUT / "answers.json", {}), lambda cid, answer: probe.save(OUT, cid, answer),
                      lambda cid: OUT / "clips" / f"{cid}.mp4")


if __name__ == "__main__":
    main()
