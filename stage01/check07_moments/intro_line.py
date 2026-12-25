"""Check 7, the intro line: one sentence over the first seconds of a clip about what was said before it
(docs/stage01/07_intro_line.md). A local model writes it; nothing here is learned from the ratings.

  python intro_line.py selftest   no data needed
  python intro_line.py chance     how often the two bars below are passed, by what is really true
  python intro_line.py dry        the clips, the size of the questions, the length of the sheet: no model
  python intro_line.py demo       the line over artificial video, with its place in the frame measured
  python intro_line.py run        the lines of the model; watches the video card, a rerun asks only what is missing
  python intro_line.py review     the lines with the transcript, numbered and mixed -> review.md for a blind check;
                                  the checker writes review_marks.json: {"1": one code of CODES, ...}
  python intro_line.py gate       the first bar: are the lines true
  python intro_line.py sheet      only after the first bar: the clips, cut one by one;
                                  then "sheet.py --dir FOLDER serve --need-bounds"
  python intro_line.py count      after the user has rated every clip: the second bar

No command prints which clip is in which group: the user must not see it.
"""
import argparse
import contextlib
import io
import json
import random
import re
import subprocess
import sys
import tempfile
import time
import zlib
from pathlib import Path
from unittest import mock

import check_pass as cp
import clip_end as ce
import end_check as ec
import run as r
import sheet as sh

OUT = ec.DATA7 / "intro_line_2512"
MODEL = "qwen3.5-9b"
JOURNAL = OUT / f"{MODEL}.calls.jsonl"
SEED = "intro-line-2512"
BEFORE = 180  # seconds of speech before the clip shown to the model
GOOD_ASKED = 30  # accepted clips that get a line too: is it true there, and does it spoil them
MAX_CHARS, MIN_QUOTE = 90, 4  # of the line; words of the quote
CODES = {"ok": "верно и поясняет завязку", "idle": "верно, но завязку не поясняет", "wrong": "неверно или не сказано до клипа",
         "spoils": "раскрывает развязку"}
# the bars, set before the run (a proposal of the author, not words of the user)
MIN_LINES, MAX_FALSE = 30, 0.10  # the first: lines checked at least; "wrong" and "spoils" among them at most
MIN_PAIRS = 8  # the second: pairs of unclear clips
GOOD_SHOWN, MIN_GOOD, MAX_SPOILED = 6, 4, 1 / 3  # accepted clips shown with the line; fewer say nothing about harm; the share turned bad, at most
MAX_VIDEO = 17 * 60  # seconds of video in the sheet; with the answers about 20 minutes

SYSTEM = f"""Ты пишешь вводную фразу к короткому клипу из записи стрима. Её покажут поверх первых секунд клипа, чтобы \
случайный зритель, который не видел стрим, понял, о чём речь.
Тебе дают карточку канала и расшифровку: сначала то, что прозвучало до клипа, после отметки «НАЧАЛО КЛИПА» — сам клип. \
Расшифровка сделана автоматически и может содержать ошибки, особенно в именах. Карточка только помогает понять речь: \
фактов из неё не бери.
Сначала реши, нужна ли фраза. Она не нужна, если клип понятен сам по себе или если до клипа не прозвучало того, что его \
поясняет. Сомневаешься — не нужна.
Если нужна:
- quote — дословная выписка из расшифровки ДО клипа, от {MIN_QUOTE} до 15 слов подряд, на которой держится фраза. Ничего в ней не меняй;
- line — одно короткое предложение, не длиннее 12 слов: что было до клипа.
Правила фразы:
- Только то, что прямо сказано до клипа. Не додумывай причин, чувств, имён и цифр.
- Не пересказывай клип и не раскрывай, чем он закончится.
- От третьего лица: «стример», а не «я» или «мы». Имён не называй, если не уверен, что они распознаны верно. Без фамилий.
- Без мата и без его пересказа.
- Донаты, которые зачитаны на стриме, — слова зрителей: не приписывай их стримеру.
Если фраза не нужна, верни needed: false и пустые строки.
Ответь только JSON: {{"needed": true или false, "quote": "...", "line": "..."}}""" + r.DONATION
SCHEMA = {"type": "object", "required": ["needed", "quote", "line"],
          "properties": {"needed": {"type": "boolean"}, "quote": r._STR, "line": r._STR}}
FIRST = re.compile(r"\b(я|мне|меня|мной|мною|мы|нас|нам|нами|мо(й|я|ё|е|и|ю|его|ей|ему|им|ими|ём|ем|их)|наш(а|е|и|у|ей|его|ему|ем|им|ими|их)?)\b", re.I)


# ── the clips ────────────────────────────────────────────────────────────────

def chosen(rated: list[dict]) -> tuple[list[dict], list[dict]]:
    """Rated clips (id, rec, s, e, ok, tags; one row per rating) -> the unclear ones and GOOD_ASKED accepted ones.
    No clip shares a second with another: the user would hear the same words in both groups."""
    by = {}
    for c in rated:
        by.setdefault(c["id"], []).append(c)
    is_unclear = {i: any("context" in c["tags"] for c in same) for i, same in by.items()}
    unclear = []
    for c in sorted((same[-1] for i, same in by.items() if is_unclear[i]), key=lambda c: (c["rec"], c["s"])):
        if ec.apart(c, unclear):
            unclear.append(c)
    good = []
    pool = sorted((same[-1] for i, same in by.items() if not is_unclear[i] and all(c["ok"] for c in same)), key=lambda c: c["id"])
    random.Random(SEED).shuffle(pool)
    for c in pool:
        if len(good) < GOOD_ASKED and ec.apart(c, unclear + good):
            good.append(c)
    return unclear, good


def clips() -> tuple[list[dict], list[dict]]:
    rated = []
    for d in [*ec.RATED, ec.OUT]:
        marks = ec.load(d / "ratings.json")
        rated += [{**{k: c[k] for k in ("id", "rec", "s", "e", "sources")}, "ok": m["ok"], "tags": m.get("tags", [])}
                  for c in ec.load(d / "sheet.json") if "ok" in (m := marks.get(c["id"], {}))]
    return chosen(rated)


def former() -> list[str]:
    """Checksums of every sheet and rating read here; "ce.sheet_sums" leaves two of the folders out."""
    return [ec.digest(d / f) for d in [*ec.RATED, ec.OUT] for f in ("sheet.json", "ratings.json")]


def texts(words: list[dict], c: dict) -> tuple[list[dict], list[dict]]:
    """Lines before the clip and lines of the clip; cut at the clip's own start, so no line belongs to both."""
    before = [w for w in words if c["s"] - BEFORE <= w["s"] < c["s"] - 0.01]
    return r.relines(before), r.relines([w for w in words if c["s"] - 0.01 <= w["s"] and w["e"] <= c["e"] + 0.01])


def shown(before: list[dict], clip: list[dict]) -> str:
    return "\n".join([*map(r.said, before), "=== НАЧАЛО КЛИПА ===", *map(r.said, clip)])


def questions() -> dict:
    """Clip id -> (clip, lines before, lines of the clip)."""
    unclear, good = clips()
    words = {rec: r.read_words(r.transcript(rec, None), marked=r.DATA / "check15" / "marked" / f"{rec}.jsonl")
             for rec in sorted({c["rec"] for c in unclear + good})}
    return {c["id"]: ({**c, "kind": kind}, *texts(words[c["rec"]], c)) for kind, cs in (("unclear", unclear), ("good", good)) for c in cs}


# ── the answer of the model ──────────────────────────────────────────────────

def plain(text: str) -> str:
    return " ".join(re.findall(r"\w+", text.lower().replace("ё", "е")))


def accept(reply: str, before: list[dict], clip: list[dict], rules: list) -> tuple[str, str]:
    """(line, "") or ("", why there is none). What a program can check without a model: the quote is really there."""
    got = r.parse_json(reply)
    if not got or not isinstance(got.get("line"), str) or not isinstance(got.get("quote"), str):
        return "", "not parsed"
    line, quote = " ".join(got["line"].split()), plain(got["quote"])
    if got.get("needed") is not True or not line:
        return "", "not needed"
    said = plain(" ".join(g["text"] for g in before))
    if len(quote.split()) < MIN_QUOTE or f" {quote} " not in f" {said} ":
        return "", "no such quote"
    if len(line) > MAX_CHARS or re.search(r"[.!?…]\s+\S", line):
        return "", "long"
    if FIRST.search(line):
        return "", "first person"
    if set(re.findall(r"\d+", line)) - set(re.findall(r"\d+", said)):
        return "", "number"
    if sh.word_hits(line, rules):
        return "", "swearing"
    return line, ""


def lines_of(qs: dict) -> dict:
    """Clip id -> (line, why not), by the journal of a finished run with this very prompt."""
    rows = r.read_journal(JOURNAL)
    if cp.left(rows, keys(qs)):
        raise SystemExit("the run is not finished: intro_line.py run")
    replies, rules = {x["id"]: x["reply"] for x in rows}, sh.swear_rules()
    return {i: accept(replies[i], b, c, rules) for i, (_, b, c) in qs.items()}


def user_text(before: list[dict], clip: list[dict]) -> str:
    return r.pass2_user(r.card_top(r.CARD), shown(before, clip))


def keys(qs: dict) -> dict:
    return {i: zlib.crc32((SYSTEM + user_text(b, c)).encode()) for i, (_, b, c) in qs.items()}


# ── the line over the video ──────────────────────────────────────────────────

def seconds(line: str) -> float:
    """Time to read: a second to notice it and 14 characters a second, from 3 to 7 s."""
    return round(min(7, max(3, 1 + len(line) / 14)), 1)


def ass(line: str, w: int, h: int) -> str:
    """At the top, on a dark box. In a vertical frame below the interface of TikTok (240 px, 11_subtitles.md);
    the subtitles are in the lower half. No line - no event: the clip still goes through the same encoding."""
    size, side, top = (60, 120, 260) if h > w else (40, 160, 36)
    text = line.replace("\\", "/").replace("{", "(").replace("}", ")")
    event = f"Dialogue: 0,0:00:00.00,0:00:{seconds(line):05.2f},I,{text}\n" if line else ""
    return (f"[Script Info]\nScriptType: v4.00+\nPlayResX: {w}\nPlayResY: {h}\nWrapStyle: 0\n\n[V4+ Styles]\n"
            "Format: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, BackColour, Bold, BorderStyle, Outline, Shadow, "
            "Alignment, MarginL, MarginR, MarginV\n"
            f"Style: I,Arial,{size},&H00FFFFFF,&H30000000,&H30000000,-1,3,12,0,8,{side},{side},{top}\n\n[Events]\n"
            f"Format: Layer, Start, End, Style, Text\n{event}")


def burn(src, dst, line: str, w: int = 1280, h: int = 720) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    (dst.parent / "line.ass").write_text(ass(line, w, h), encoding="utf-8")
    part = dst.with_suffix(".part.mp4")
    # ffmpeg runs in the folder of the file: a Windows path inside a filter needs escaping
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-filter_threads", "1", "-threads", "2", "-i", str(src), "-vf", "ass=line.ass",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-threads", "2", "-c:a", "copy", "-movflags", "+faststart",
                    str(part)], check=True, cwd=dst.parent)
    (dst.parent / "line.ass").unlink()
    part.replace(dst)


def whole(clip, want: float) -> bool:
    got = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "stream=codec_type,duration", "-of", "json", str(clip)],
                         capture_output=True, text=True, check=True).stdout
    long = {x["codec_type"]: float(x["duration"]) for x in json.loads(got)["streams"] if "duration" in x}
    return all(abs(long.get(k, 0) - want) <= 0.3 for k in ("video", "audio"))


def boxes(clip) -> list[tuple[float, int, int]]:
    """(second, top, bottom) of what is brighter than black, frame by frame."""
    out = subprocess.run(["ffmpeg", "-v", "error", "-i", clip.name, "-vf", "bbox=min_val=100,metadata=print:file=-", "-f", "null", "-"],
                         capture_output=True, text=True, check=True, cwd=clip.parent).stdout
    found = re.findall(r"pts_time:([\d.]+)\n(?:lavfi\.bbox\.x\d=\d+\n)*lavfi\.bbox\.y1=(\d+)\n(?:lavfi\.bbox\.x\d=\d+\n)*lavfi\.bbox\.y2=(\d+)", out)
    return [(float(t), int(a), int(b)) for t, a, b in found]


def demo(_a) -> None:
    """No recording: a test picture to look at and a black one where only the line is bright."""
    line = "Проверочная вводная фраза: здесь одно предложение о том, что было до начала ролика."
    for w, h in ((1280, 720), (1080, 1920)):
        for name, source in (("picture", f"testsrc2=s={w}x{h}:r=30:d=9"), ("black", f"color=black:s={w}x{h}:r=30:d=9")):
            src, dst = OUT / "demo" / f"{name}_{h}_src.mp4", OUT / "demo" / f"{name}_{h}.mp4"
            src.parent.mkdir(parents=True, exist_ok=True)
            subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", source, "-f", "lavfi", "-i", "sine=d=9", "-c:v", "libx264",
                            "-preset", "veryfast", "-pix_fmt", "yuv420p", "-threads", "2", "-c:a", "aac", str(src)], check=True)
            burn(src, dst, line, w, h)
            assert whole(dst, 9), dst
        seen = boxes(dst)
        assert seen and seen[0][0] == 0 and abs(seen[-1][0] - seconds(line)) < 0.1, seen[-1:]
        print(f"{w}x{h}: {len(line)} characters, {seconds(line)} s on the screen, from {min(a for _, a, _ in seen)} "
              f"to {max(b for *_, b in seen)} px of {h}")


# ── the two bars ─────────────────────────────────────────────────────────────

def min_fewer(pairs: int) -> int:
    """So many fewer "unclear" clips with the line: with either number a useless line gets through about as rarely."""
    return 3 if pairs < 10 else 4


def first_bar(codes: list[str]) -> dict:
    n = {k: codes.count(k) for k in CODES}
    false = n["wrong"] + n["spoils"]
    few = len(codes) < MIN_LINES
    return {"lines": len(codes), **n, "answer": "too few" if few else "passed" if false <= MAX_FALSE * len(codes) else "not passed"}


def split(unclear: list[dict], good: list[dict]) -> list[dict]:
    """Clips with a true line -> the sheet, each with "group": "line", "none" (pairs of unclear clips of near length,
    one of each at random) or "good" (accepted before, all with the line). The shortest go first: more pairs in the time."""
    long = lambda c: c["e"] - c["s"]  # noqa: E731
    out = [{**c, "group": "good"} for c in sorted(good, key=long)[:GOOD_SHOWN]]
    left, rng, pairs = MAX_VIDEO - sum(map(long, out)), random.Random(SEED), 0
    unclear = sorted(unclear, key=long)
    for a, b in zip(unclear[::2], unclear[1::2]):
        left -= long(a) + long(b)
        if left < 0:
            break
        pair = [a, b]
        rng.shuffle(pair)
        out += [{**pair[0], "group": "line"}, {**pair[1], "group": "none"}]
        pairs += 1
    if pairs < MIN_PAIRS:
        raise SystemExit(f"{pairs} pairs of unclear clips, {MIN_PAIRS} are needed: no sheet, it would show nothing")
    return out


def second_bar(rows: list[dict]) -> dict:
    """Rows with group, ok, unclear -> the numbers and the answer."""
    n = {g: {"of": len(mine := [x for x in rows if x["group"] == g]), "unclear": sum(x["unclear"] for x in mine),
             "ok": sum(x["ok"] for x in mine)} for g in ("line", "none", "good")}
    spoiled = n["good"]["of"] - n["good"]["ok"]
    parts = {"fewer unclear": n["none"]["unclear"] - n["line"]["unclear"] >= min_fewer(n["line"]["of"]), "no fewer good": n["line"]["ok"] >= n["none"]["ok"],
             "accepted clips not spoiled": spoiled <= MAX_SPOILED * n["good"]["of"]}
    good = "passed" if n["good"]["of"] >= MIN_GOOD else "benefit seen, harm not measured"
    return {**n, "spoiled": spoiled, **parts, "answer": good if all(parts.values()) else "not passed"}


# ── steps ────────────────────────────────────────────────────────────────────

def dry(_a) -> None:
    qs = questions()
    unclear, good = ([c for c, *_ in qs.values() if c["kind"] == k] for k in ("unclear", "good"))
    size = [len(SYSTEM + user_text(b, c)) for _, b, c in qs.values()]
    print(f"{len(unclear)} unclear clips, {len(good)} accepted; {len(qs)} questions, characters: middle {sorted(size)[len(size) // 2]}, longest {max(size)}")
    print("words before the clip, fewest:", sorted(sum(len(g["text"].split()) for g in b) for _, b, _ in qs.values())[:5])
    rng, res = random.Random(1), {}
    for share in (0.5, 0.6, 0.7, 0.8, 1.0):  # of the clips that get a true line
        res[share] = got = []
        for _ in range(300):
            try:
                s = split([c for c in unclear if rng.random() < share], [c for c in good if rng.random() < share])
                got.append((sum(c["group"] == "line" for c in s), sum(c["e"] - c["s"] for c in s) / 60))
            except SystemExit:
                pass
        mid = lambda k: round(sorted(x[k] for x in got)[len(got) // 2], 1) if got else None  # noqa: E731
        print(f"a true line at {share:.0%} of the clips: a sheet in {len(got) / 300:.0%} of cases, pairs {mid(0)}, minutes of video {mid(1)}")


def run(_a) -> None:
    sums = former()
    ce.guard(OUT, "ask", script=__file__)
    if former() != sums:
        raise SystemExit("the former sheets or ratings changed")


def ask(_a) -> None:
    """The calls; started by "run", which watches the video card."""
    sh.swear_rules()  # no list - no lines
    qs = questions()
    key = keys(qs)
    todo = cp.left(r.read_journal(JOURNAL), key)
    if not todo:
        return print("done before, nothing to ask")
    r.OUT, r.PARALLEL, r.SLOT_CTX = OUT, 1, 8192  # the server log goes to our folder; one slot: less memory
    server, _ = r.start_server(MODEL, 99)
    try:
        for i in todo:
            t = time.time()
            reply, use = r.ask(SYSTEM, user_text(*qs[i][1:]), SCHEMA, 200)
            with open(JOURNAL, "a", encoding="utf-8") as f:
                f.write(json.dumps({"id": i, "key": key[i], "reply": reply, "in": use.get("prompt_tokens", 0),
                                    "out": use.get("completion_tokens", 0), "sec": round(time.time() - t, 2)}, ensure_ascii=False) + "\n")
    finally:
        server.terminate()
        server.wait()
    print(len(todo), "asked")


def numbered(got: dict) -> dict:
    """Number in the blind check -> clip id: both kinds mixed, only clips with a line."""
    ids = sorted(i for i, (line, _) in got.items() if line)
    random.Random(SEED + " review").shuffle(ids)
    return {str(n): i for n, i in enumerate(ids, 1)}


def review(_a) -> None:
    qs = questions()
    got = lines_of(qs)
    why = [w for _, w in got.values()]
    print("no line:", {w: why.count(w) for w in sorted(set(why) - {""})})  # by reason, not by kind of clip
    text = "Коды: " + "; ".join(f"{k} — {v}" for k, v in CODES.items()) + "\n"
    for n, i in numbered(got).items():
        text += f"\n## {n}\n\nФРАЗА: {got[i][0]}\n\n{shown(*qs[i][1:])}\n"
    (OUT / "review.md").write_text(text, encoding="utf-8")
    print(len(numbered(got)), "lines to check, sha256", ec.digest(OUT / "review.md"))


def checked(got: dict) -> dict:
    """Clip id -> code of the blind check; every line must have one."""
    of, marks = numbered(got), ec.load(OUT / "review_marks.json")
    if marks.keys() != of.keys() or not set(marks.values()) <= CODES.keys():
        raise SystemExit("review_marks.json: one known code for every number, nothing else")
    return {i: marks[n] for n, i in of.items()}


def gate(_a) -> None:
    result = first_bar(list(checked(lines_of(questions())).values()))
    sh.swipe.write_json(OUT / "gate.json", result)
    print(json.dumps(result, ensure_ascii=False, indent=1))


def sheet(_a) -> None:
    if (OUT / "sheet.json").exists():
        raise SystemExit("the sheet is there")
    qs, rules = questions(), sh.swear_rules()
    got = lines_of(qs)
    codes = checked(got)
    if first_bar(list(codes.values()))["answer"] != "passed":
        raise SystemExit("the first bar is not passed: no sheet")
    true = [qs[i][0] for i, code in codes.items() if code in ("ok", "idle")]
    items = split(*([c for c in true if c["kind"] == k] for k in ("unclear", "good")))
    random.Random(SEED + " order").shuffle(items)
    items.sort(key=lambda c: c["rec"])  # the page goes by recordings
    groups = {c["id"]: c["group"] for c in items}
    sums, sh.OUT = former(), OUT / "cut"
    for c in items:
        (sh.OUT / c["rec"]).mkdir(parents=True, exist_ok=True)
        want = c["id"]
        sh.cut(c)
        assert c["id"] == want, "the id of a clip is made of its borders"
        clip = OUT / c["rec"] / "clips" / f"{want}.mp4"
        burn(sh.OUT / c["rec"] / "clips" / clip.name, clip, "" if c["group"] == "none" else got[want][0])
        if not whole(clip, c["e"] - c["s"]):
            raise SystemExit(f"a clip is not whole: {clip.name}")
    items = [{**{k: c[k] for k in ("id", "rec", "s", "e")}, "sources": c["sources"][:1]} for c in items]  # the former caption in both groups
    sh.drop_swearing(items, rules)
    if former() != sums:
        raise SystemExit("the former sheets or ratings changed")
    sh.swipe.write_json(OUT / "groups.json", groups)
    sh.swipe.write_json(OUT / "sheet.json", items)
    print(f"{len(items)} clips, {sum(c['e'] - c['s'] for c in items) / 60:.1f} min")


def count(_a) -> None:
    items, groups = ec.load(OUT / "sheet.json"), ec.load(OUT / "groups.json")
    marks = ec.load(OUT / "ratings.json") if (OUT / "ratings.json").exists() else {}
    if left := ec.unanswered(items, marks):
        raise SystemExit(f"{len(left)} clips of {len(items)} are not rated or have no answer about the borders, nothing is counted yet: {left}")
    result = second_bar([{"group": groups[c["id"]], "ok": marks[c["id"]]["ok"], "unclear": "context" in marks[c["id"]].get("tags", [])} for c in items])
    result["remarks about clips with the line"] = sum(bool(marks[i].get("why")) for i, g in groups.items() if g != "none")
    sh.swipe.write_json(OUT / "result.json", result)
    print(json.dumps(result, ensure_ascii=False, indent=1))


def chance(_a, n: int = 4000) -> None:
    rng = random.Random(1)
    for lines in (30, 45, 60):
        print(f"first bar, {lines} lines, passed by the real share of false ones:", {p: round(sum(first_bar(
            ["wrong" if rng.random() < p else "ok" for _ in range(lines)])["answer"] == "passed" for _ in range(n)) / n, 2)
            for p in (0.03, 0.05, 0.1, 0.15, 0.2, 0.3)})
    # an unclear clip is accepted in 1 case of 10 (3 of 31 so far), one that became clear - in half (a guess);
    # an accepted clip turns bad on a second view in 2 cases of 10 (07_moments.md)
    def one(group, p, bad):
        if group == "good":
            return {"group": group, "unclear": False, "ok": rng.random() >= bad}
        unclear = rng.random() < p
        return {"group": group, "unclear": unclear, "ok": rng.random() < (0.1 if unclear else 0.5)}
    for pairs in (8, 9, 10, 12):
        for p0, p1, bad in ((0.8, 0.8, 0.2), (0.6, 0.6, 0.2), (0.8, 0.6, 0.2), (0.8, 0.4, 0.2), (0.7, 0.35, 0.2), (0.8, 0.25, 0.2), (0.8, 0.4, 0.5)):
            got = [second_bar([one("none", p0, bad) for _ in range(pairs)] + [one("line", p1, bad) for _ in range(pairs)]
                              + [one("good", 0, bad) for _ in range(GOOD_SHOWN)]) for _ in range(n)]
            print(f"second bar, {pairs} pairs, unclear {p0} -> {p1}, accepted turn bad {bad}: passed", round(sum(x["answer"] == "passed" for x in got) / n, 2),
                  "| fewer unclear alone", round(sum(x["fewer unclear"] for x in got) / n, 2))
    # what a sheet of clips never seen before would give: one in five is unclear
    for size in (12, 200):
        for p1 in (0.1, 0.05):
            a, b = ([sum(rng.random() < p for _ in range(size)) for _ in range(n)] for p in (0.2, p1))
            print(f"new clips, {size} + {size}, unclear 0.2 -> {p1}: the difference is past 1.64 errors in",
                  round(sum(x - y > 1.64 * ((x + y) * (1 - (x + y) / 2 / size)) ** 0.5 and x > y for x, y in zip(a, b)) / n, 2))


def selftest(_a) -> None:
    words = [{"s": float(t), "e": t + 0.9, "w": f" слово{t}" + ("." if t % 10 == 9 else "")} for t in range(400)]
    b, c = texts(words, {"s": 300.0, "e": 320.9})
    assert b[0]["s"] == 120 and b[-1]["e"] < 300 and c[0]["s"] == 300 and c[-1]["e"] == 320.9
    assert shown(b, c).count("=== НАЧАЛО КЛИПА ===") == 1 and shown(b, c).split("=== НАЧАЛО КЛИПА ===\n")[1].startswith("слово300")

    before = [{"text": "Он вчера купил ёлку за 500 рублей,", "speaker": None}, {"text": "и она упала.", "speaker": "donation"}]
    clip, rules = [{"text": "Теперь 7 котов на ней.", "speaker": None}], [("mat", re.compile("бяка"))]
    say = lambda line="Стример вчера купил ёлку за 500 рублей.", quote="купил елку за 500 рублей, и она", needed=True: accept(  # noqa: E731
        json.dumps({"needed": needed, "quote": quote, "line": line}, ensure_ascii=False), before, clip, rules)
    assert say() == ("Стример вчера купил ёлку за 500 рублей.", "")
    assert say(needed=False)[1] == say(line=" ")[1] == "not needed" and accept("нет", before, clip, rules)[1] == "not parsed"
    assert say(quote="купил елку за 600 рублей")[1] == say(quote="купил елку")[1] == say(quote="теперь 7 котов на ней")[1] == "no such quote"
    assert say(quote="упил елку за 500 рублей")[1] == "no such quote" and say(line="Это бяка.")[1] == "swearing"  # not from the middle of a word
    assert say(line="Стример купил 7 ёлок.")[1] == "number" and say(line="Мы купили ёлку.")[1] == say(line="Стример искал мою ёлку.")[1] == "first person"
    assert say(line="а" * 91)[1] == say(line="Купил ёлку. Она упала.")[1] == "long"

    mark = lambda i, s, ok=True, tags=(): {"id": i, "rec": "x", "s": s, "e": s + 20, "ok": ok, "tags": list(tags)}  # noqa: E731
    unclear, good = chosen([mark("a", 0), mark("a", 0, False, ["context"]), mark("b", 10, False, ["context"]), mark("c", 15), mark("d", 50),
                            mark("e", 90, False), mark("d", 50), mark("f", 130), mark("f", 130, False)])
    assert [x["id"] for x in unclear] == ["a"] and {x["id"] for x in good} == {"d"}  # b and c overlap a, f was once refused

    of = lambda n, start, step=0: [{"id": f"{start}-{k}", "s": 0, "e": start + k * step} for k in range(n)]  # noqa: E731
    got = split(of(25, 20, 1), of(9, 30))
    kinds = [x["group"] for x in got]
    assert kinds.count("good") == GOOD_SHOWN and kinds.count("line") == kinds.count("none") == 12 and len({x["id"] for x in got}) == len(got)
    assert abs(sum((x["e"]) * (1 if x["group"] == "line" else -1) for x in got if x["group"] != "good")) <= 12  # near lengths
    assert got == split(of(25, 20, 1), of(9, 30)) and sum(x["e"] for x in split(of(30, 50), of(9, 30))) <= MAX_VIDEO
    try:
        split(of(15, 20), of(9, 30))
        raise AssertionError("too few pairs must not make a sheet")
    except SystemExit:
        pass

    assert first_bar(["ok"] * 27 + ["wrong", "spoils", "wrong"])["answer"] == "passed" and first_bar(["idle"] * 29)["answer"] == "too few"
    assert first_bar(["ok"] * 26 + ["wrong"] * 4)["answer"] == first_bar(["ok"] * 26 + ["spoils"] * 4)["answer"] == "not passed"
    rows = lambda line, none, bad, pairs=10: [{"group": g, "unclear": k < u, "ok": k >= u if g != "good" else k >= bad}  # noqa: E731
                                    for g, u, m in (("line", line, pairs), ("none", none, pairs), ("good", 0, 6)) for k in range(m)]
    assert second_bar(rows(4, 8, 2))["answer"] == "passed"
    assert [second_bar(x)["answer"] for x in (rows(5, 8, 0), rows(4, 8, 3), rows(8, 4, 0))] == ["not passed"] * 3
    assert [second_bar(rows(4, none, 0, 9))["answer"] for none in (7, 6)] == ["passed", "not passed"]
    fewer = lambda left: [x for k, x in enumerate(rows(4, 8, 0)) if k < 20 + left]  # noqa: E731
    assert [second_bar(fewer(k))["answer"] for k in (4, 3, 0)] == ["passed"] + ["benefit seen, harm not measured"] * 2
    worse = [{**x, "ok": x["ok"] and x["group"] != "line"} for x in rows(4, 8, 0)]
    assert second_bar(worse)["fewer unclear"] and second_bar(worse)["answer"] == "not passed"

    assert (seconds("а" * 10), seconds("а" * 56), seconds("а" * 90)) == (3, 5, 7)
    assert "Dialogue" not in ass("", 1280, 720) and "0:00:05.00,I,(б)" in ass("(б)" + " " * 53, 1280, 720)
    order = numbered({str(k): ("фраза" if k % 3 else "", "") for k in range(30)})
    assert list(order) == [str(k) for k in range(1, 21)] and list(order.values()) != sorted(order.values())
    selftest_steps()
    print("selftest ok")


def selftest_steps() -> None:
    """From the answers of a model to the count, in a folder of its own: invented clips and answers, no video."""
    def refused(step, part):
        try:
            step(None)
        except SystemExit as e:
            assert part in str(e), e
        else:
            raise AssertionError(f"{step.__name__} must refuse: {part}")

    word = lambda i: [{"s": 0, "e": 1, "text": f"до клипа {i} была покупка", "speaker": None}]  # noqa: E731
    qs = {f"{kind}{k}": ({"id": f"{kind}{k}", "rec": "x", "s": 0, "e": 20 + k, "kind": kind, "sources": [{"caption": "тема"}, {}]}, word(k), word(k))
          for kind in ("unclear", "good") for k in range(24)}
    burned, quiet = {}, contextlib.redirect_stdout(io.StringIO())
    with tempfile.TemporaryDirectory() as d, quiet, mock.patch.multiple(
            sys.modules[__name__], OUT=Path(d), JOURNAL=Path(d) / "calls.jsonl", questions=lambda: qs, user_text=lambda b, c: b[0]["text"],
            former=lambda: [], whole=lambda *_: True, burn=lambda src, dst, line: burned.update({dst.stem: line})), \
            mock.patch.multiple(sh, OUT=Path(d), swear_rules=lambda: [], cut=lambda c: None):
        put = lambda name, x: (Path(d) / name).write_text(json.dumps(x), encoding="utf-8")  # noqa: E731
        with mock.patch.object(ce, "guard") as guard:
            run(None)
        guard.assert_called_once_with(Path(d), "ask", script=__file__)  # without "script" the guard starts clip_end.py
        refused(review, "not finished")
        rows = [{"id": i, "key": k, "reply": json.dumps({"needed": i != "good0", "quote": qs[i][1][0]["text"], "line": f"Фраза {i}."})}
                for i, k in keys(qs).items()]
        JOURNAL.write_text("".join(json.dumps({**x, "reply": x["reply"].replace(x["id"], "была")}) + "\n" for x in rows), encoding="utf-8")
        review(None)
        of = numbered(lines_of(qs))
        assert len(of) == 47 and "good0" not in of.values()
        text = (Path(d) / "review.md").read_text(encoding="utf-8")
        assert text.count("ФРАЗА:") == 47 and "good" not in text and "unclear" not in text  # the checker sees no kind
        marks = dict.fromkeys(of, "ok")
        for bad in ({k: v for k, v in marks.items() if k != "1"}, {**marks, "48": "ok"}, {**marks, "1": "maybe"}):
            put("review_marks.json", bad)
            refused(gate, "one known code")
        put("review_marks.json", {**marks, **dict.fromkeys("12345", "spoils")})  # 5 of 47 give the ending away
        refused(sheet, "first bar")
        put("review_marks.json", {**marks, "1": "wrong"})
        gate(None)
        sheet(None)
        refused(sheet, "is there")
        groups, items = ec.load(Path(d) / "groups.json"), ec.load(Path(d) / "sheet.json")
        assert groups.keys() == burned.keys() == {c["id"] for c in items} and of["1"] not in groups
        assert all(bool(burned[i]) == (g != "none") for i, g in groups.items()) and "none" in groups.values()
        assert all(c.keys() == {"id", "rec", "s", "e", "sources"} and len(c["sources"]) == 1 for c in items)  # nothing names the group
        refused(count, "not rated")
        done = {i: {"ok": g != "none", "bounds": ["ok"], "tags": ["context"] * (g == "none")} for i, g in groups.items()}
        put("ratings.json", {i: m for i, m in done.items() if i != items[0]["id"]})
        refused(count, "1 clips of")
        put("ratings.json", done)
        count(None)
        assert ec.load(Path(d) / "result.json")["answer"] == "passed"


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {f.__name__: f for f in (selftest, chance, dry, demo, run, ask, review, gate, sheet, count)}))
    args = ap.parse_args()
    r.low_priority()
    steps[args.cmd](args)
