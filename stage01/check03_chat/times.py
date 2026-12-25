"""Check 3, step 3.4: how far the stamps of the chat are from the recording, by the data already on the disk.

  python times.py selftest       made-up chats with a known shift; no data needed
  python times.py count          К1-З1..З5: numbers only; the same goes to check03/times_2512/result.json
  python times.py parts          added after the count: the lag by half-hours, and the reading side of К1-З4 around its jump

The way of matching and the rule of the verdicts: docs/stage01/03_chat.md, step 3.4 (written before the first count).
No message, word, nickname or id is printed or kept.
"""
import json
import random
import re
import sys
import wave
from collections import Counter, defaultdict
from pathlib import Path
from statistics import median

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "check07_moments"))
from common.paths import DATA, labels  # noqa: E402
from common.swipe import write_json  # noqa: E402
from chat_text import BOT, LINE  # noqa: E402
from run import CHAT_BIN, chat_bursts, read_words  # noqa: E402  (check 7)

RECORDS = [f"К1-З{n}" for n in range(1, 6)]
STEM, SAID_MAX, WRITTEN_MAX, AGAIN = 6, 10, 50, 60  # letters of a stem (a word has 5 and more); rare words only; a repeat of one author, s
NEAR = 60  # seconds each side where a link is looked for
WORDS, CLIPS = dict(base=(61, 120), smooth=3, least=30), dict(base=(121, 300), smooth=15, least=20)
REACT, READ, BOTH = (1, NEAR), (-NEAR, 0), (-NEAR, NEAR)
FAR, SHIFTS, LEVEL = 600, 200, 0.01  # the control: the chat moved in a circle by 10 minutes and more
BLOCK, BOOT = 300, 500  # seconds of the recording resampled together
LIVE = (-90, 300)  # a clip made during the stream, as in check 4


def stems(text: str) -> set[str]:
    return {w[:STEM] for w in re.findall(r"[а-я]{5,}", text.lower().replace("ё", "е"))}


def word_pairs(said: list, written: list) -> list[tuple[float, float]]:
    """said: (second, word), written: (second, author, text) -> (second of the word, second of a message with it)."""
    speech, chat, last = defaultdict(list), defaultdict(list), {}
    for t, w in said:
        for x in stems(w):
            speech[x].append(t)
    for t, who, text in written:
        for x in stems(text):
            if t - last.get((who, x), -AGAIN) >= AGAIN:
                chat[x].append(t + 0.5)  # the stamp is cut to a second
            last[who, x] = t
    return [(a, b) for x, ts in speech.items() if len(ts) <= SAID_MAX and len(chat[x]) <= WRITTEN_MAX for a in ts for b in chat[x]]


def table(pairs: list, length: int) -> tuple[list[int], list[Counter]]:
    """Pairs by the lag in a circle (index = lag, the control is the same table elsewhere) and by block of the recording."""
    ring, blocks = [0] * length, [Counter() for _ in range(length // BLOCK + 1)]
    for a, b in pairs:
        k = round(b - a)
        ring[k % length] += 1
        if abs(k) <= 300:
            blocks[min(int(a), length) // BLOCK][k] += 1
    return ring, blocks


def excess(h, side: tuple, base: tuple, signs=(1, -1)) -> list[tuple[int, float]]:
    """Pairs of every lag of the side above the level of the lags farther away."""
    level = sum(h(s * k) for k in range(base[0], base[1] + 1) for s in signs) / (len(signs) * (base[1] - base[0] + 1))
    return [(k, h(k) - level) for k in range(side[0], side[1] + 1)]


def quartiles(ex: list) -> list[float] | None:
    total, acc, out = sum(n for _, n in ex), 0, []
    if total <= 0:
        return None
    for k, n in ex:
        acc += n
        while len(out) < 3 and acc >= total * (len(out) + 1) / 4:
            out.append(k)
    return out


def top(ex: list, smooth: int) -> tuple[float, int]:
    return max((sum(n for _, n in ex[i:i + smooth]), ex[i + smooth // 2][0]) for i in range(len(ex) - smooth + 1))


def merged(blocks: list[Counter]) -> Counter:
    out = Counter()
    for b in blocks:
        out.update(b)
    return out


def interval(xs: list) -> list[float] | None:
    xs = sorted(x for x in xs if x is not None)
    return [round(xs[int(len(xs) * 0.025)], 1), round(xs[int(len(xs) * 0.975)], 1)] if len(xs) > BOOT * 0.9 else None


def found(ring: list[int], side: tuple, how: dict, signs=(1, -1)) -> tuple[list, dict]:
    """The pairs above the level and their peak against the peaks of the moved chat."""
    n = len(ring)
    real = excess(lambda k: ring[k % n], side, how["base"], signs)
    peak, at = top(real, how["smooth"])
    moves = [FAR + i * (n - 2 * FAR) // SHIFTS for i in range(SHIFTS)]
    chance = [top(excess(lambda k: ring[(k + m) % n], side, how["base"], signs), how["smooth"])[0] for m in moves]
    out = {"p": round((1 + sum(c >= peak for c in chance)) / (1 + SHIFTS), 3), "pairs": round(sum(x for _, x in real)),
           "peak": at, "peak_pairs": round(peak), "control_peak_max": round(max(chance))}
    return real, {**out, "linked": out["p"] < LEVEL and out["pairs"] >= how["least"]}


def link(ring: list[int], blocks: list[Counter], side: tuple, how: dict, rnd: random.Random) -> dict:
    """Is there a link on this side, where it lies, and has it moved from the first third to the last one."""
    real, out = found(ring, side, how)
    if not out["linked"]:
        return out

    def middle(bs):
        q = quartiles(excess(merged(bs).__getitem__, side, how["base"]))
        return q and q[1]

    def again(bs):
        return middle(rnd.choices(bs, k=len(bs)))

    out["quartiles"], out["ci"] = quartiles(real), interval([again(blocks) for _ in range(BOOT)])
    third = len(blocks) // 3
    first, last = blocks[:third], blocks[-third:]
    out["thirds"] = [middle(first), middle(blocks[third:-third]), middle(last)]
    out["thirds_pairs"] = [round(sum(x for _, x in excess(merged(b).__getitem__, side, how["base"]))) for b in (first, blocks[third:-third], last)]
    if min(out["thirds_pairs"][0], out["thirds_pairs"][2]) >= how["least"]:
        two = [(again(first), again(last)) for _ in range(BOOT)]
        out["growth"], out["growth_ci"] = out["thirds"][2] - out["thirds"][0], interval([b - a for a, b in two if None not in (a, b)])
    return out


def marks(ring: list[int], side=REACT, base=WORDS["base"], signs=(1, -1)) -> dict:
    """From a word to the mark of the burst: the mark stands at the start of its bin, 0..CHAT_BIN s before the message."""
    ex = excess(lambda k: ring[k % len(ring)], side, base, signs)
    out = Counter()
    for k, n in ex:
        for d in range(CHAT_BIN):
            out[k - d] += n / CHAT_BIN
    total = sum(out.values())
    return {"quartiles": quartiles(sorted(out.items())), "before_cause": round(sum(n for k, n in out.items() if k < 0) / total, 2),
            "later_30": round(sum(n for k, n in out.items() if k > 30) / total, 2)}


def clip_groups(clips: list[dict]) -> list[tuple[float, float]]:
    """Clips that start within half a minute are one event: the median start and the median end."""
    groups = []
    for c in sorted(clips, key=lambda c: c["offset"]):
        if groups and c["offset"] - groups[-1][0]["offset"] < 30:
            groups[-1].append(c)
        else:
            groups.append([c])
    return [(median(c["offset"] for c in g), median(c["offset"] + c["length"] for c in g)) for g in groups]


def clock(clips: list[dict], created: float, length: float, rnd: random.Random) -> dict:
    """The time a live clip was made against its place in the recording: does the difference grow along the recording."""
    rows = [(c["offset"], c["created"] - created - c["offset"] - c["length"]) for c in clips]
    rows = [(at, d) for at, d in rows if LIVE[0] <= d <= LIVE[1]]
    ends = [[d for at, d in rows if at < length / 3], [d for at, d in rows if at >= length * 2 / 3]]
    out = {"clips": len(rows), "median": round(median(d for _, d in rows), 1), "ends_clips": [len(x) for x in ends]}
    if min(map(len, ends)) >= CLIPS["least"]:
        out["growth"] = round(median(ends[1]) - median(ends[0]), 1)
        out["growth_ci"] = interval([median(rnd.choices(ends[1], k=len(ends[1]))) - median(rnd.choices(ends[0], k=len(ends[0]))) for _ in range(BOOT)])
    return out


def load(rec: str) -> tuple[Path, int, list, list]:
    """The chat file, the seconds transcribed, the words and the messages of these seconds."""
    chat = DATA / "check03" / rec / f"{rec}_chat_d1.txt"
    with wave.open(str(DATA / "check06" / "audio" / f"{rec}.wav")) as w:
        heard = w.getnframes() // w.getframerate()  # of К1-З5 only the first three hours were transcribed
    rows = [m for x in chat.read_text(encoding="utf-8").splitlines() if (m := LINE.match(x)) and not BOT.search(m[4].strip())]
    written = [(int(m[1]) * 3600 + int(m[2]) * 60 + int(m[3]), m[4], m[5]) for m in rows]
    written = [x for x in written if x[0] < heard]
    said = [(w["s"], w["w"]) for w in read_words(DATA / "check06" / "transcripts" / f"{rec}__large-v3__b8.jsonl", heard)]
    return chat, heard, said, written


def count() -> None:
    known, result = json.loads((DATA / "check04" / "К1.json").read_text(encoding="utf-8")), {}
    for rec in RECORDS:
        rnd, (chat, heard, said, written) = random.Random(rec), load(rec)
        bins = [b["s"] for b in chat_bursts(chat)]
        in_burst = [x for x in written if x[0] // CHAT_BIN * CHAT_BIN in set(bins)]
        starts = [b for b in bins if b - CHAT_BIN not in set(bins)]
        video = next(v for v in known["videos"] if v["id"] in str(labels()[rec]))
        clips = [c for c in known["clips"] if c["video"] == video["id"] and c["offset"] is not None]
        groups = clip_groups(clips)
        words, burst = table(word_pairs(said, written), heard), table(word_pairs(said, in_burst), heard)
        out = {"bursts": len(starts), "clip_groups": len(groups), "react": link(*words, REACT, WORDS, rnd), "read": link(*words, READ, WORDS, rnd),
               "burst_react": link(*burst, REACT, WORDS, rnd), "clock": clock(clips, video["created"], video["length"], rnd)}
        if out["burst_react"]["linked"]:
            out["marks"] = marks(burst[0])
        for i, name in enumerate(("clip_start", "clip_end")):
            out[name] = link(*table([(g[i], b) for g in groups for b in starts], video["length"]), BOTH, CLIPS, rnd)
        result[rec] = out
        print(rec, json.dumps(out, ensure_ascii=False), flush=True)
    out = DATA / "check03" / "times_2512" / "result.json"
    out.parent.mkdir(exist_ok=True)
    write_json(out, result)


def parts() -> None:
    how = dict(base=(121, 300), smooth=5, least=30)  # the far level: the pairs of К1-З4 reach beyond a minute
    for rec in RECORDS:
        chat, heard, said, written = load(rec)
        pairs = word_pairs(said, written)
        for at in range(0, heard, 1800):
            out = found(table([x for x in pairs if at <= x[0] < at + 1800], heard)[0], BOTH, how)[1]
            print(rec, f"{at // 60} min:", f"peak at {out['peak']} s, {out['peak_pairs']} pairs" if out["linked"] else "no link", out)
        if rec == "К1-З4":
            for at in range(1200, 2400, 300):
                print(rec, f"{at // 60}-{at // 60 + 5} min:", found(table([x for x in pairs if at <= x[0] < at + 300], heard)[0], BOTH, how)[1])
            for a, b in ((0, 1800), (1800, heard)):  # late stamps would move the reading from below zero to 15..30 s
                ring = table([x for x in pairs if a <= x[0] < b], heard)[0]
                for side in ((-30, 0), (1, 30)):
                    print(rec, a, b, side, found(ring, side, {**WORDS, "smooth": 5}, signs=(-1,))[1])
            bins = {x["s"] for x in chat_bursts(chat)}
            burst = word_pairs(said, [x for x in written if x[0] // CHAT_BIN * CHAT_BIN in bins])
            print(rec, "marks after the jump:", marks(table([x for x in burst if x[0] >= 1800], heard)[0], (1, 120), WORDS["base"], (-1,)))


def made_up(shift, linked=True) -> tuple:
    """Two hours: viewers repeat a word 6-14 s after it is said, the streamer reads a message 4-8 s after it; stamps are late by "shift"."""
    rnd, said, written = random.Random(1), [], []
    names = ["".join(rnd.choices("абвгдежз", k=6)) for _ in range(1500)]
    for i, w in enumerate(names):
        t = rnd.uniform(100, 7100)
        said.append((t, w))
        at = t + (rnd.uniform(6, 14) if i % 2 else -rnd.uniform(4, 8)) if linked else rnd.uniform(100, 7100)
        written.append((int(at + shift(t)), f"a{i}", f"вот {w}!"))
        written += [(int(rnd.uniform(0, 7200)), f"b{i}{j}", w) for j in range(3)]  # the same word by chance
    return table(word_pairs(said, sorted(written)), 7200)


def selftest() -> None:
    assert stems("Ёлочки, но ёлочками!") == {"елочки", "елочка"} and stems("так") == set()
    assert word_pairs([(5, "слово")], [(9, "a", "слово"), (20, "a", "слово"), (90, "a", "слово")]) == [(5, 9.5), (5, 90.5)]
    assert word_pairs([(5, "слово")] * (SAID_MAX + 1), [(9, "a", "слово")]) == []
    assert quartiles([(1, 1), (2, 2), (3, 1)]) == [1, 2, 2] and quartiles([(1, -1)]) is None
    rnd = random.Random(2)
    a, b = (link(*made_up(lambda t: 0), side, WORDS, rnd) for side in (REACT, READ))
    assert a["linked"] and abs(a["quartiles"][1] - 10) <= 1 and b["linked"] and abs(b["quartiles"][1] + 6) <= 1, (a, b)
    assert a["growth_ci"][0] <= 0 <= a["growth_ci"][1], a
    c, d = (link(*made_up(lambda t: 3), side, WORDS, rnd) for side in (REACT, READ))  # late stamps move both sides alike
    assert abs(c["quartiles"][1] - 13) <= 1 and abs(d["quartiles"][1] + 3) <= 1, (c, d)
    e = link(*made_up(lambda t: t / 2000), REACT, WORDS, rnd)  # 2.4 s from the first third to the last
    assert e["growth_ci"][0] > 0 and abs(e["growth"] - 2.4) <= 1, e
    assert not any(link(*made_up(lambda t: 0, linked=False), side, WORDS, rnd)["linked"] for side in (REACT, READ))
    f, g = (link(*made_up(lambda t: t / 2000 - 2), side, WORDS, rnd) for side in (REACT, READ))  # drift is seen on both sides
    assert f["growth_ci"][0] > 0 and g["growth_ci"][0] > 0, (f, g)
    late, _ = table([(at, at + 20) for at in range(700, 6700, 100)], 7200)  # a burst 20 s after a clip is a positive lag
    assert link(late, _, BOTH, CLIPS, rnd)["quartiles"][1] == 20
    assert found(made_up(lambda t: 0)[0], (-30, 0), WORDS, signs=(-1,))[1]["linked"]
    assert BOT.search("nightbot") and not BOT.search("robotnik")
    ring = [0] * 7200
    ring[5] = 60
    assert marks(ring)["before_cause"] == round(9 / 15, 2), marks(ring)  # 5 s after the word: 9 places of 15 put the mark before it
    clips = [{"offset": o, "length": 30, "created": 1000 + o + 30 + o / 1000} for o in range(0, 9000, 50)]
    assert clip_groups(clips[:2] + [{"offset": 10, "length": 30}]) == [(5, 35), (50, 80)]
    k = clock(clips, 1000, 9000, rnd)
    assert k["clips"] == 180 and abs(k["growth"] - 6) < 0.2 and k["growth_ci"][0] > 0, k
    print("selftest ok")


if __name__ == "__main__":
    {"selftest": selftest, "count": count, "parts": parts}[sys.argv[1] if len(sys.argv) == 2 else "selftest"]()
