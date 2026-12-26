"""SEL-12, step 2: the ten clips of select_run.cs against those of "B2d" after joining. Prints numbers only.

  python tools/stage02/select_dozens.py <own data folder of select_run.cs>
  python tools/stage02/select_dozens.py selftest

The rule is that of docs/CLIPS_SPEC.md, SEL-12, written before the run: a clip has the mark of a rated clip of the
reference set if both borders differ by not more than 2 s; clips without a mark count first as bad in the new list and
as good in the old one.
"""

import json
import sqlite3
import sys
from pathlib import Path

import select_compare as sc

NEAR = 2


def same(a: dict, b: dict) -> bool:
    return abs(a["s"] - b["s"]) <= NEAR and abs(a["e"] - b["e"]) <= NEAR


def mark(clip: dict, rated: list[dict]) -> str:
    near = [x for x in rated if same(clip, x)]
    if not near:
        return "none"
    return "good" if min(near, key=lambda x: abs(clip["s"] - x["s"]) + abs(clip["e"] - x["e"]))["good"] else "bad"


def count(marks: list[str]) -> tuple[int, int, int]:
    return marks.count("good"), marks.count("bad"), marks.count("none")


def accepted(new: tuple[int, int, int], old: tuple[int, int, int]) -> bool:
    return new[0] >= old[0] + old[2] and new[1] + new[2] <= old[1]


def unrated(lists: dict, marks: dict) -> list[dict]:
    """The clips without a mark of one recording; the same clip of both lists once."""
    open_ = [c for k in lists for c, m in zip(lists[k], marks[k], strict=True) if m == "none"]
    return [c for i, c in enumerate(open_) if not any(same(c, x) for x in open_[:i])]


def dozens(folder: Path, own: list = ()):
    """(N, reference clips, {"new", "old": the tens}, {"new", "old": their marks}) of the five recordings.
    own: clips the user rated later (rate_select.py); they count only where the reference set has no mark."""
    reference = json.loads((sc.DATA7 / "viewer_clips_2512" / "reference.json").read_text(encoding="utf-8"))["clips"]
    base = sqlite3.connect(f"{(folder / 'clipforge.db').as_uri()}?mode=ro", uri=True)
    for n in range(1, 6):
        rated = [c for c in reference if c["rec"] == f"К1-З{n}"]
        rows = base.execute("SELECT start_s, end_s FROM candidates WHERE recording_id = ? AND not_clip_reason IS NULL ORDER BY place", (str(n),))
        lists = {"new": [{"s": s, "e": e} for s, e in rows], "old": sc.one_run(n, [], {})["clips"][:10]}
        later = [c for c in own if c["rec"] == f"К1-З{n}"]
        marks = {k: [m if (m := mark(c, rated)) != "none" else mark(c, later) for c in v] for k, v in lists.items()}
        yield n, rated, lists, marks


def main(folder: Path, own: list = ()) -> None:
    total, open_clips = {"new": [], "old": []}, 0
    print("recording | new: good bad none | B2d: good bad none | the same clips")
    for n, rated, lists, marks in dozens(folder, own):
        for k, v in marks.items():
            total[k] += v
        both = sum(any(same(c, x) for x in lists["old"]) for c in lists["new"])
        open_clips += len(unrated(lists, marks))
        print(f"З{n} | {count(marks['new'])} | {count(marks['old'])} | {both}")
        if n == 1:  # the same questions as now, unlike B2d
            speed = sc.one_run(0, [], {})["clips"][:10]
            print(f"З1, run of 25.12.2026 | {count([mark(c, rated) for c in speed])} | the same as new: {sum(any(same(c, x) for x in speed) for c in lists['new'])}")
    new, old = count(total["new"]), count(total["old"])
    print(f"all | {new} | {old}\naccepted{'' if own else ' without the user'}: {accepted(new, old)}; clips without a mark to rate: {open_clips}")


def selftest() -> None:
    rated = [{"s": 10, "e": 50, "good": True}, {"s": 12.5, "e": 50, "good": False}]
    assert [mark({"s": s, "e": 50}, rated) for s in (8, 7.9, 10, 12, 14.5, 14.6)] == ["good", "none", "good", "bad", "bad", "none"]
    assert mark({"s": 10, "e": 52.1}, rated) == "none"
    assert accepted((40, 10, 0), (38, 10, 2)) and not accepted((40, 9, 1), (39, 9, 2)) and not accepted((39, 9, 2), (39, 10, 1))


if __name__ == "__main__":
    selftest() if sys.argv[1:] == ["selftest"] else main(Path(sys.argv[1]))
