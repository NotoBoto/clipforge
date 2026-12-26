"""DON-6 of docs/CLIPS_SPEC.md, parts 1 and 2, over the folder made by donation_run.cs. Prints numbers only.

  python donation_check.py <own data folder> [--windows]    --windows: part 2 only, after a run without the model

Part 2 needs a list of donations not in roubles. It was made before the search was chosen, on К1-З1...З5, from every frame
(one in 2 s) where the template "RUB" scored below 0.6 and a bright line stood at the centre: at least 100 points wide with
gaps up to 40, its middle within 45 points of the middle of the frame, 12-75 % of it brighter than 200. There were 141 such
places, all looked at. On the frames with "RUB" the same rule loses 135 of 4,800, so the list may lack one, too.

The list has 7 donations not in roubles, 5 of К1-З1 and 2 of К1-З2: fewer than 10, so by DON-6 the accuracy on them is not
measured, whatever the count shows. 5 more are in roubles, which the template missed over a white page. The search is
chosen on donations in roubles and on frames without donations of К1-З3...З5 only; none of the 7 is there.
"""

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "stage01"))
from common.paths import BASE  # noqa: E402

# {"foreign": [[recording, [start, end]], ...], "roubles": the same, "other": the same}; seconds, outside the repository
LISTED = BASE.parent / "app-dev" / "donations" / "listed.json"
FOREIGN, KNOWN = 7, ("1", 16590)  # how many there are; the donation of the control set that stage 1 missed


def read(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def overlaps(a, b) -> bool:
    return a[0] < b[1] and b[0] < a[1]


def windows(own: Path, rec: str) -> list:
    return [(w["start"], w["end"]) for w in read(own / "recordings" / rec / "alerts.json")]


def template_windows(rec: str) -> list:
    return [(w["s"], w["e"]) for w in read(BASE / "check15" / f"alerts_К1-З{rec}.json")]


def new_windows(own: Path) -> list:
    """What the program found and the template of stage 1 did not see at all."""
    return [(rec, w) for rec in "12345" for w in windows(own, rec) if not any(overlaps(w, t) for t in template_windows(rec))]


def part1(own: Path) -> bool:
    """A line of the control set counts as marked when more than half of its words are, as in stage 1."""
    words = {rec: read(own / "recordings" / rec / "marked.json") for rec in "13"}
    lines = []
    for c in read(BASE / "check15" / "control.json"):
        inside = [w["Donation"] for w in words[c["rec"][-1]] if c["s"] <= w["Start"] and w["End"] <= c["e"]]
        assert inside, "a line of the control set without words"
        lines.append((c["truth"], sum(inside) * 2 > len(inside)))
    found, wrong = lines.count(("donation", True)), lines.count(("streamer", True))
    print(f"part 1: donations found {found} of {found + lines.count(('donation', False))} (at least 54), "
          f"lines of the streamer marked {wrong} of {wrong + lines.count(('streamer', False))} (0)")
    return found >= 54 and wrong == 0


def part2(own: Path) -> bool:
    listed = read(LISTED)
    assert len(listed["foreign"]) == FOREIGN
    found = [any(overlaps(w, f) for f in windows(own, rec)) for rec, w in listed["foreign"]]
    known = next(ok for (rec, w), ok in zip(listed["foreign"], found) if (rec, w[0]) == KNOWN)
    print(f"part 2: not in roubles found {sum(found)} of {FOREIGN} (at least 8 of 10), the known miss {'found' if known else 'missed'}; "
          "fewer than 10 in the list: the accuracy is not measured")
    roubles = [any(overlaps(w, f) for f in windows(own, rec)) for rec, w in listed["roubles"]]
    print(f"in roubles, missed by the template: found {sum(roubles)} of {len(roubles)}")
    return known and sum(found) * 10 >= FOREIGN * 8


def main(own: Path, whole: bool) -> None:
    for rec in "12345":
        now, before = windows(own, rec), template_windows(rec)
        lost = sum(not any(overlaps(b, n) for n in now) for b in before)
        print(f"recording {rec}: windows {len(now)}, by the template of stage 1 {len(before)}, of them lost {lost}")
    print("new windows, for part 3 (donation_page.py):", len(new_windows(own)))
    passed = [part1(own)] if whole else []
    passed.append(part2(own))
    print("passed" if all(passed) else "NOT passed")


if __name__ == "__main__":
    main(Path(sys.argv[1]), "--windows" not in sys.argv)
