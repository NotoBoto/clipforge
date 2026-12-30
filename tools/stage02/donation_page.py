"""DON-6, part 3: the page where the user says "a donation or not" about up to 40 pieces of the recordings of stage 1.

  python donation_page.py make <own data folder of donation_run.cs>    cards and clips; not again once there are answers
  python donation_page.py serve [folder]    the page on http://127.0.0.1:8733, this PC only; Ctrl+C to stop
  python donation_page.py count [own data folder]    after the answers: how many of the new windows are not donations; with a folder
                                            of a later run only the windows it still has: the same cards, so not a new check

The cards are the new windows (found by the program, unseen by the template "RUB"), and among them 12 bright lines the
program did not take, so that the page itself does not tell the answer. What is what lies in key.json, which the page never
sends. Everything lies in app-dev/donations/page; an answer is written at once, and the page goes on where it stopped.
"""

import json
import random
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "stage01"))
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402
from donation_check import LISTED, new_windows, overlaps, read, windows  # noqa: E402

OUT = BASE.parent / "app-dev" / "donations" / "page"
PORT, CARDS, OTHERS = 8733, 40, 12
FORM = {
    "title": "Донаты",
    "group": "Канал",
    "right": "донат",
    "left": "не донат",
    "groups": [
        {
            "key": "what",
            "title": "Что это",
            "when": False,
            "options": [["chat", "сообщение чата"], ["game", "игра или видео"], ["page", "страница или программа"], ["none", "ничего нет"]],
        },
        {"key": "sure", "title": "Уверены?", "when": True, "options": [["yes", "да"], ["no", "не уверен(а)"]]},
    ],
}


def make(own: Path) -> None:
    if (OUT / "answers.json").exists():
        sys.exit(f"there are answers already, the cards stay as they are: {OUT}")
    chance = random.Random(26)
    new = new_windows(own)
    picked = [(rec, w, "new") for rec, w in (new if len(new) <= CARDS else chance.sample(new, CARDS))]
    found = {rec: windows(own, rec) for rec in "12345"}
    others = [(rec, w, "not taken") for rec, w in read(LISTED)["other"] if not any(overlaps(w, f) for f in found[rec])]
    picked += chance.sample(others, min(len(others), OTHERS, CARDS - len(picked)))
    chance.shuffle(picked)
    (OUT / "clips").mkdir(parents=True, exist_ok=True)
    donations = {rec: [(d["Start"], d["End"]) for d in read(own / "recordings" / rec / "shown.json")] for rec in "12345"}
    cards, key = [], {}
    for n, (rec, (start, end), kind) in enumerate(picked):
        name = f"c{n:02}"
        begin, video = max(0, start - 1), BASE / "check05" / f"К1-З{rec}" / f"К1-З{rec}_full.mp4"
        subprocess.run(
            ["ffmpeg", "-nostdin", "-v", "error", "-y", "-ss", str(begin), "-i", str(video), "-t", str(min(end + 1 - begin, 12)), "-vf", "scale=1280:720"]
            + ["-c:v", "libx264", "-crf", "23", "-c:a", "aac", "-movflags", "+faststart", str(OUT / "clips" / f"{name}.mp4")],
            check=True,
        )
        line = ["Вверху по центру кадра", "есть оповещение о донате: имя, сумма и валюта?"]
        cards.append({"id": name, "group": "К1", "video": True, "lines": [line]})
        key[name] = {"rec": rec, "start": start, "end": end, "kind": kind, "marks": (start, end) in donations[rec]}
    swipe.write_json(OUT / "key.json", key)
    swipe.write_json(OUT / "cards.json", cards)
    print(len(cards), "cards, of them new windows:", sum(k["kind"] == "new" for k in key.values()), "of", len(new))


def serve(folder: Path) -> None:
    def answers() -> dict:
        return read(folder / "answers.json") if (folder / "answers.json").exists() else {}

    def save(card: str, answer: dict) -> None:
        swipe.write_json(folder / "answers.json", {**answers(), card: answer})

    swipe.serve(PORT, FORM, lambda: read(folder / "cards.json"), answers, save, lambda card: folder / "clips" / f"{card}.mp4")


def count(own: Path | None) -> None:
    key, answers = read(OUT / "key.json"), read(OUT / "answers.json")
    if own:
        found = {rec: windows(own, rec) for rec in "12345"}
        shown = {rec: [(d["Start"], d["End"]) for d in read(own / "recordings" / rec / "shown.json")] for rec in "12345"}
        key = {card: k | {"marks": (k["start"], k["end"]) in shown[k["rec"]]} for card, k in key.items() if (k["start"], k["end"]) in found[k["rec"]]}
    new = [card for card, k in key.items() if k["kind"] == "new"]
    # A window without a sum in the text the model read marks nothing (DON-4): counted apart.
    for name, cards in (("new windows", new), ("of them taken for donations", [card for card in new if key[card]["marks"]])):
        wrong = sum(answers[card]["ok"] is False for card in cards if card in answers)
        left = sum(card not in answers for card in cards)
        result = f"{left} not answered yet" if left else "passed" if cards and wrong * 20 <= len(cards) else "NOT passed"
        result = "the same cards, not a new check" if own else result
        print(f"part 3, {name}: {len(cards)}, not donations {wrong} (not more than 1 of 20): {result}")


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "make":
        make(Path(sys.argv[2]))
    elif sys.argv[1:2] == ["serve"] and len(sys.argv) <= 3:
        serve(Path(sys.argv[2]) if len(sys.argv) == 3 else OUT)
    elif sys.argv[1:2] == ["count"] and len(sys.argv) <= 3:
        count(Path(sys.argv[2]) if len(sys.argv) == 3 else None)
    else:
        sys.exit(__doc__)
