"""Check 3: chat of a recording with TwitchDownloader, inside the chat frames of
docs/stage01/03_chat_client_id.md (one thread, .txt, no -E). Chat with nicknames stays in the data folder.

  python run.py download К1-З3 --tag d1      download (after the recording itself, never in parallel)
  python run.py stats    К1-З3 --tag d1      counts and the busiest minutes
  python run.py compare  К1-З3 d1 2512       two downloads of one chat: counts only
  python run.py seconds  К1-З3 d1 2512       added after the comparison: whole seconds missing, the ceiling of a second
  python run.py selftest                     the comparison on a made-up chat; no data, no requests

The first download (d1) lies in check03/<label>/, a repeat in a folder of its own: check03/repeat_<tag>/<label>/.
What is compared and the rule of the verdict: docs/stage01/03_chat.md, "Повторное скачивание".
"""
import argparse
import re
import subprocess
import sys
import time
from collections import Counter, defaultdict
from pathlib import Path
from statistics import median

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "check05_video"))
from common.paths import DATA, labels  # noqa: E402
from common.twitch_turn import twitch_turn  # noqa: E402
from run import CLI, check_frames  # noqa: E402  (check05: the recording must be inside the frames)

OUT = DATA / "check03"
STAMP = re.compile(r"^\[(\d+):(\d\d):(\d\d)\]")
LINE = re.compile(r"^\[(\d+):(\d\d):(\d\d)\] ([^:]*):(.*)$")  # [h:mm:ss] nickname: text
MOVED = 60  # seconds: farther apart, the same words of one author are two messages
SHARE, RUN, RUN_AUTHORS = 0.01, 20, 3  # the rule: at most 1 % on each side, and no 20 messages in a row of 3 and more authors
BUSY, BUSY_SIDE = 10, 3  # messages a second on average over 3 seconds each side: an empty second there is not a lull
CHAT_TIMEOUT = 3600  # seconds; a hang is a failure (chat frame 3): stop and report


def chat_file(label: str, tag: str) -> Path:
    return (OUT if tag == "d1" else OUT / f"repeat_{tag}") / label / f"{label}_chat_{tag}.txt"


def messages(label: str, tag: str) -> list:
    return [x for x in chat_file(label, tag).read_text(encoding="utf-8").splitlines() if x.strip()]


def download(label: str, tag: str):
    check_frames(label)
    target = chat_file(label, tag)
    target.parent.mkdir(parents=True, exist_ok=True)
    if target.exists():
        sys.exit(f"{target.name} already exists")
    log = target.with_suffix(".log")
    cmd = [str(CLI), "chatdownload", "-u", labels()[label], "-o", str(target), "-t", "1",
           "--timestamp-format", "Relative", "--collision", "Exit", "--banner", "false",
           "--temp-path", str(DATA / "tmp"), "--log-level", "Status,Info,Warning,Error,Verbose"]
    started = time.time()
    with open(log, "wb") as f:
        try:
            code = subprocess.run(cmd, stdout=f, stderr=subprocess.STDOUT, timeout=CHAT_TIMEOUT).returncode
        except subprocess.TimeoutExpired:
            code = -1
    print(f"{label} chat {tag}: exit {code}, {time.time() - started:.0f} s")
    if code != 0:  # frame 3 of the chat frames: stop and report, change nothing
        sys.exit(f"{label}: chat download FAILED - see {log.name}; stop and tell the user")
    stats(label, tag)


def stats(label: str, tag: str):
    rows = messages(label, tag)
    minutes = Counter()
    unstamped = 0
    for x in rows:
        m = STAMP.match(x)
        if m:
            minutes[int(m.group(1)) * 60 + int(m.group(2))] += 1
        else:
            unstamped += 1  # a line break inside a message
    last = max(minutes) if minutes else 0
    print(f"{label} chat {tag}: {len(rows) - unstamped} messages, {unstamped} lines without a stamp, "
          f"last stamp at minute {last}, {len(set(rows))} distinct lines")
    counts = sorted(minutes.values())
    if counts:
        print(f"  per minute: median {counts[len(counts) // 2]}, max {counts[-1]}, "
              f"minutes without messages {last + 1 - len(minutes)}")
        print("  busiest minutes (h:mm x count):",
              ", ".join(f"{m // 60}:{m % 60:02d} x{n}" for m, n in minutes.most_common(5)))


def pair(a: list, b: list, key, near: int = 0) -> list[tuple[int, int]]:
    """Pairs of rows (second, author, text) equal by the key and not more than `near` seconds apart; each row is used once."""
    left = defaultdict(list)
    for j, x in enumerate(b):
        left[key(x)].append(j)
    out = []
    for i, x in enumerate(a):
        js = left[key(x)]
        j = min(js, key=lambda j: abs(b[j][0] - x[0]), default=None)
        if j is not None and abs(b[j][0] - x[0]) <= near:
            js.remove(j)
            out.append((i, j))
    return out


def side(rows: list, only: list, other: list) -> dict:
    """The messages found on one side only: how many, whose, and whether they lie in one piece."""
    gone, authors = set(only), {x[1] for x in other}
    run, best = [], []
    for i in range(len(rows)):
        run = run + [i] if i in gone else []
        best = max(best, run, key=len)
    minutes, full = Counter(rows[i][0] // 60 for i in only), Counter(x[0] // 60 for x in rows)
    return {"only": len(only), "share": len(only) / len(rows), "authors": len({rows[i][1] for i in only}),
            "of_absent_authors": sum(rows[i][1] not in authors for i in only),
            "minutes": len(minutes), "minute_max": max(minutes.values(), default=0),
            "worst_minute": round(max((n / full[m] for m, n in minutes.items()), default=0), 3),
            "run": len(best), "run_authors": len({rows[i][1] for i in best}), "run_at": rows[best[0]][0] if best else None}


def difference(a: list, b: list) -> dict:
    """Rows (second, author, text) of two downloads. The .txt has no message ids, so the three fields stand for the id."""
    ia, ib, pairs = list(range(len(a))), list(range(len(b))), {}
    for name, key, near in (("same", lambda x: x, 0), ("moved", lambda x: x[1:], MOVED),
                            ("text", lambda x: x[:2], 0), ("author", lambda x: (x[0], x[2]), 0)):
        found = [(ia[i], ib[j]) for i, j in pair([a[i] for i in ia], [b[j] for j in ib], key, near)]
        used_a, used_b = {i for i, _ in found}, {j for _, j in found}
        ia, ib, pairs[name] = [i for i in ia if i not in used_a], [j for j in ib if j not in used_b], found
    shifts = [b[j][0] - a[i][0] for i, j in pairs["moved"]]
    out = {**{k: len(v) for k, v in pairs.items()}, "shift": (min(shifts), median(shifts), max(shifts)) if shifts else None,
           "lost": side(a, ia, b), "new": side(b, ib, a)}
    out["repeats"] = all(x["share"] <= SHARE and not (x["run"] >= RUN and x["run_authors"] >= RUN_AUTHORS)
                         for x in (out["lost"], out["new"]))
    return out


def by_second(a: list, b: list) -> dict:
    """Where the difference lies: seconds empty in one download, seconds empty in both amid a busy chat, messages per second."""
    ca, cb = (Counter(x[0] for x in rows) for rows in (a, b))
    names_a, names_b = {x[1] for x in a}, {x[1] for x in b}
    a_gone, b_gone = [t for t in cb if t not in ca], [t for t in ca if t not in cb]
    both = {t: max(ca[t], cb[t]) for t in ca | cb}
    around = [t for t in range(BUSY_SIDE, max(both) - BUSY_SIDE) if t not in both
              and sum(both.get(t + k, 0) for k in range(-BUSY_SIDE, BUSY_SIDE + 1)) >= BUSY * 2 * BUSY_SIDE]
    only_a, only_b = list((Counter(a) - Counter(b)).elements()), list((Counter(b) - Counter(a)).elements())
    renamed = {(only_a[i][1], only_b[j][1]) for i, j in pair(only_a, only_b, lambda x: (x[0], x[2]))}
    beside = {t + k for t in a_gone + b_gone for k in (-1, 1)} & set(ca) & set(cb)
    top = max(both.values())
    return {"empty_in_first": (len(a_gone), sum(cb[t] for t in a_gone)), "empty_in_second": (len(b_gone), sum(ca[t] for t in b_gone)),
            "empty_in_both_amid_busy": len(around), "busy_seconds": sum(n >= BUSY for n in both.values()),
            "top": top, "seconds_at": {n: sum(c == n for c in ca.values()) for n in range(top - 3, top + 1)},
            "at_top_share": round(sum(c == top for c in ca.values()) * top / len(a), 3),
            "beside_empty_equal": (sum(ca[t] == cb[t] for t in beside), len(beside)),
            "empty_at": [[f"{t // 3600}:{t // 60 % 60:02d}:{t % 60:02d}" for t in sorted(x)] for x in (a_gone, b_gone)],
            "name_changes": len(renamed), "old_name_gone_new_appeared": sum(x not in names_b and y not in names_a for x, y in renamed)}


def compare(label: str, a: str, b: str, how):
    rows = []
    for tag in (a, b):
        lines = messages(label, tag)
        found = [m for x in lines if (m := LINE.match(x))]
        rows.append([(int(m[1]) * 3600 + int(m[2]) * 60 + int(m[3]), m[4], m[5]) for m in found])
        print(f"{label} {tag}: {len(found)} messages, {len(lines) - len(found)} lines not read as a message")
    for k, v in how(*rows).items():
        print(f"  {k}: {v}")


def selftest():
    a = [(i, f"a{i % 50}", f"t{i}") for i in range(3000)]
    d = difference(a, a)
    assert d["same"] == 3000 and d["repeats"] and d["lost"]["only"] == d["new"]["only"] == 0, d
    b = [x for i, x in enumerate(a) if i % 300]  # ten messages lost one by one
    b[0], b[10], b[20] = (b[0][0] + 4, *b[0][1:]), (*b[10][:2], "other"), (b[20][0], "renamed", b[20][2])
    d = difference(a, b)
    assert (d["moved"], d["text"], d["author"], d["shift"]) == (1, 1, 1, (4, 4, 4)), d
    assert d["lost"]["only"] == 10 and d["lost"]["run"] == 1 and d["new"]["only"] == 0 and d["repeats"], d
    d = difference(a, a[:600] + a[625:])  # a piece of 25 is under 1 % and still fails
    assert d["lost"]["run"] == 25 and d["lost"]["run_at"] == 600 and d["lost"]["share"] < SHARE and not d["repeats"], d
    assert d["lost"]["worst_minute"] == round(25 / 60, 3), d
    assert difference(a, a[:600] + a[619:])["repeats"] and not difference(a, a[:600] + a[620:])["repeats"]  # 19 and 20 in a row
    two = [(t, f"b{t % 2}" if 600 <= t < 625 else who, x) for t, who, x in a]
    assert difference(two, two[:600] + two[625:])["repeats"]  # 25 in a row of two authors only
    assert [difference([(0, "x", "y")], [(t, "x", "y")])["moved"] for t in (60, 61)] == [1, 0]
    assert not difference(a[:600] + a[625:], a)["repeats"]  # the same when the first download is the one with the hole
    d = difference(a, [x for x in a if x[1] != "a7"])  # one author gone: scattered, over 1 %
    assert d["lost"]["of_absent_authors"] == 60 and d["lost"]["run"] == 1 and not d["repeats"], d
    d = difference([(5, "x", "42"), (5, "x", "42"), (500, "x", "42")], [(5, "x", "42"), (700, "x", "42")])  # repeats are counted
    assert (d["same"], d["moved"], d["lost"]["only"], d["new"]["only"]) == (1, 0, 2, 1), d
    busy = [(t, f"a{i}", "x") for t in range(100) for i in range(12)]
    d = by_second([x for x in busy if x[0] not in (20, 50)], [x for x in busy if x[0] not in (30, 50)])
    assert (d["empty_in_first"], d["empty_in_second"], d["empty_in_both_amid_busy"], d["top"]) == ((1, 12), (1, 12), 1, 12), d
    assert d["beside_empty_equal"] == (4, 4) and d["empty_at"] == [["0:00:20"], ["0:00:30"]] and d["name_changes"] == 0, d
    assert d["busy_seconds"] == 99 and d["seconds_at"] == {9: 0, 10: 0, 11: 0, 12: 98} and d["at_top_share"] == 1, d
    d = by_second(busy, [(t, "new" if who == "a3" else who, x) for t, who, x in busy])
    assert d["name_changes"] == d["old_name_gone_new_appeared"] == 1, d
    assert LINE.match("[1:02:03] nick: a: b").groups() == ("1", "02", "03", "nick", " a: b")
    assert chat_file("L", "d1").parent == OUT / "L" and chat_file("L", "2512").parent == OUT / "repeat_2512" / "L"
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["download", "stats", "compare", "seconds", "selftest"])
    ap.add_argument("label", nargs="?")
    ap.add_argument("tags", nargs="*")
    ap.add_argument("--tag", default="d1")
    a = ap.parse_args()
    if a.mode == "selftest":
        selftest()
    elif not a.label:
        ap.error("a label is needed")
    elif a.mode == "download":
        with twitch_turn():
            download(a.label, a.tag)
    elif a.mode == "stats":
        stats(a.label, a.tag)
    else:
        compare(a.label, *a.tags, difference if a.mode == "compare" else by_second)
