"""Check 15: mark the words a speech synthesizer reads from donation alerts, before moments are picked
(plan/STAGE_01.md, check 15; docs/stage01/15_donations.md).

The alert of K1 is a line "<name> - <sum> RUB" at the top centre of the frame with the text under it, the same
on every scene. `scan` finds the line by its "RUB" (template, processor only), `read` has the frame model
copy the text of each alert, `mark` aligns that text with the check 6 transcript: only words that match the
text on the screen become "donation". Everything stays in the data folder (check15).

  python run.py selftest                       no data and no model needed
  python run.py template К1-З2 6421 1066 30    cut the "RUB" template from a frame -> rub.png (once)
  python run.py scan                           every recording -> scan_<recording>.json (needs OpenCV: the
                                               python of the OpenShorts environment, as check 9)
  python run.py read                           crops of the alerts, then the frame model over them; journaled,
                                               a rerun continues where it stopped (needs the video card)
  python run.py mark                           -> marked/<recording>.jsonl, alerts_<recording>.json
  python run.py check                          control.json against the marks: found / missed / wrongly marked
  python run.py clips                          the clips of the check 7 sheet: how much of a clip is donation words, by model
"""
import argparse
import base64
import difflib
import json
import re
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402
from check07_moments.run import ASR, low_priority  # noqa: E402

OUT = DATA / "check15"
RECS = ("К1-З1", "К1-З2", "К1-З3", "К1-З4")
STEP = 2  # seconds between the frames `scan` looks at: the recordings have a key frame every 2 s
BAND = (384, 14, 1152, 64)  # x, y, w, h at 1920x1080: where the "<name> - <sum> RUB" line can be
TEXT = (300, 8, 1320, 260)  # the line and the text under it: what the frame model reads
TPL = (76, 34)  # size of the "RUB" template
WHITE = 200  # the line is white: a pixel counts when its darkest channel is brighter than this
HIT = 0.6  # template score from which a frame shows an alert (docs: "Порог шаблона")
BEFORE, AFTER = 4, 30  # seconds around the time an alert is on the screen where its words are looked for
MIN_BLOCK = 4  # letters: shorter common pieces of the two texts are chance
GAP = 4  # word index distance between two common pieces of one reading: up to 3 words between them
MIN_LETTERS = 8  # common letters below which nothing is marked: a short word alone is chance
MIN_SHARE, LONG = 0.5, 10  # marked when half of the alert text is found or one common piece is this long
VOICE = ["голосовое", "сообщение"]  # what the alert shows instead of a text when the donor sent a recording
PORT = 8715
PROMPT = ("Это полоса из кадра стрима с оповещением о донате. Перепиши дословно: header — строка "
          "«имя - сумма RUB», text — весь текст сообщения под ней, без переносов строк. Текста нет — пустая строка. "
          "Ничего не исправляй и не добавляй.")
SCHEMA = {"type": "object", "required": ["header", "text"],
          "properties": {"header": {"type": "string"}, "text": {"type": "string"}}}


# ── scheme: pure functions, covered by selftest ──────────────────────────────

def tokens(text: str) -> list[str]:
    return re.findall(r"[a-zа-я0-9]+", text.lower().replace("ё", "е"))


def alerts(scores: list[float], step: float = STEP, hit: float = HIT) -> list[tuple[float, float]]:
    """Times an alert is on the screen: runs of frames with the template. A frame without it ends the run:
    alerts in a queue follow each other with one empty frame between them."""
    out = []
    for i, s in enumerate(scores):
        if s >= hit:
            if out and i * step == out[-1][1]:
                out[-1][1] = (i + 1) * step
            else:
                out.append([i * step, (i + 1) * step])
    return [tuple(a) for a in out]


def match(said: list[str], shown: list[str]) -> tuple[int, int] | None:
    """Where the text of an alert (`shown`, tokens) is read out in the speech (`said`, tokens): the first and
    the last word index, or None. Letters are compared, not words: the recognizer hears the synthesizer with
    mistakes and the frame model misreads small letters. Often only a part is read out: the streamer skips
    the alert or talks over it, so a long common piece is enough."""
    a, b = " ".join(said), " ".join(shown)
    starts, pos = [], 0  # letter offset of every word of `said`
    for w in said:
        starts.append(pos)
        pos += len(w) + 1
    word = lambda at: max(i for i, s in enumerate(starts) if s <= at)  # noqa: E731
    first = lambda m: word(m.a + (a[m.a] == " "))  # noqa: E731  a piece may begin with the gap before a word
    last = lambda m: word(m.a + m.size - 1 - (a[m.a + m.size - 1] == " "))  # noqa: E731
    size = lambda m: len(a[m.a:m.a + m.size].replace(" ", ""))  # noqa: E731
    chains = []  # common pieces that follow each other closely; a stray piece far away is a chain of its own
    for m in difflib.SequenceMatcher(None, a, b, autojunk=False).get_matching_blocks():
        if size(m) < MIN_BLOCK:
            continue
        if chains and first(m) - last(chains[-1][-1]) <= GAP:
            chains[-1].append(m)
        else:
            chains.append([m])
    if not chains:
        return None
    best = max(chains, key=lambda c: sum(map(size, c)))
    letters = sum(map(size, best))
    if letters < MIN_LETTERS or (letters < MIN_SHARE * len(b.replace(" ", "")) and max(map(size, best)) < LONG):
        return None
    return first(best[0]), last(best[-1])


def mark_words(words: list[dict], found: list[dict]) -> list[bool]:
    """words of a recording, alerts [{"s", "e", "text"}] -> for every word: is it read from an alert."""
    flags = [False] * len(words)
    for al in found:
        shown = tokens(al["text"])
        idx = [i for i, w in enumerate(words) if al["s"] - BEFORE <= w["s"] <= al["e"] + AFTER]
        said, owner = [], []  # a word of the recognizer can hold several tokens ("кто-то") or none ("-")
        for i in idx:
            for t in tokens(words[i]["w"]):
                said.append(t)
                owner.append(i)
        al["words"] = None
        if shown and said and (m := match(said, shown)):
            al["words"] = [owner[m[0]], owner[m[1]]]
            for i in range(owner[m[0]], owner[m[1]] + 1):
                flags[i] = True
    return flags


def window_words(words: list[dict], found: list[dict]) -> list[bool]:
    """The cheap way for comparison: every word said while an alert is on the screen."""
    return [any(al["s"] <= (w["s"] + w["e"]) / 2 < al["e"] for al in found) for w in words]


def speaker_lines(words: list[dict], flags: list[bool]) -> list[dict]:
    """Lines as check 7 builds them (relines), also cut where the speaker changes: a line has one speaker."""
    out = []
    for w, d in zip(words, flags):
        who = "donation" if d else "streamer"
        last = out[-1] if out else None
        if (last is None or last["speaker"] != who or last["text"][-1:] in ".?!…" or w["s"] - last["e"] > 1
                or w["e"] - last["s"] > 15):
            out.append({"s": w["s"], "e": w["e"], "text": w["w"].strip(), "speaker": who})
        else:
            last["e"], last["text"] = w["e"], f"{last['text']} {w['w'].strip()}"
    return out


def share(words: list[dict], flags: list[bool], s: float, e: float) -> float | None:
    """Share of donation words among the words that lie in [s, e]; None without words."""
    inside = [d for w, d in zip(words, flags) if s <= w["s"] and w["e"] <= e]
    return sum(inside) / len(inside) if inside else None


def tally(truth: list[str], guess: list[bool]) -> dict:
    """found / missed donations and streamer lines wrongly marked (the worst mistake: the speech is lost)."""
    return {"donations": truth.count("donation"), "streamer": truth.count("streamer"),
            "found": sum(g for t, g in zip(truth, guess) if t == "donation"),
            "missed": sum(not g for t, g in zip(truth, guess) if t == "donation"),
            "wrong": sum(g for t, g in zip(truth, guess) if t == "streamer")}


# ── data ─────────────────────────────────────────────────────────────────────

def rec_path(rec: str) -> Path:  # as check09_frame/run.py, which cannot be imported without mediapipe
    return DATA / "check05" / rec / f"{rec}_full.mp4"


def load_words(rec: str) -> list[dict]:
    src = DATA / "check06" / "transcripts" / f"{rec}__{ASR}.jsonl"
    return [w for line in src.read_text(encoding="utf-8").splitlines() if line.strip()
            for w in json.loads(line)["words"]]


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def write_json(path: Path, data) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")
    tmp.replace(path)


def white(img):
    import numpy as np
    return (img.min(axis=2) > WHITE).astype(np.uint8) * 255


def template(a) -> None:
    import cv2
    import numpy as np
    w, h = TPL
    raw = subprocess.run(["ffmpeg", "-v", "error", "-ss", str(a.t), "-i", str(rec_path(a.rec)), "-frames:v", "1",
                          "-vf", f"crop={w}:{h}:{a.x}:{a.y}", "-f", "rawvideo", "-pix_fmt", "bgr24", "-"],
                         capture_output=True, check=True).stdout
    OUT.mkdir(parents=True, exist_ok=True)
    cv2.imwrite(str(OUT / "rub.png"), white(np.frombuffer(raw, np.uint8).reshape(h, w, 3)))


def scan(a) -> None:
    """Template score of one frame every STEP seconds of each recording. A finished recording is not redone."""
    import cv2
    import numpy as np
    tpl = cv2.imread(str(OUT / "rub.png"), cv2.IMREAD_GRAYSCALE)
    assert tpl is not None, "no rub.png: run `template` first"
    x, y, w, h = BAND
    for rec in a.recs:
        dst = OUT / f"scan_{rec}.json"
        if dst.exists():
            continue
        t, scores = time.time(), []
        cmd = ["ffmpeg", "-v", "error", "-skip_frame", "nokey", "-i", str(rec_path(rec)), "-an",
               "-vf", f"fps=1/{STEP},crop={w}:{h}:{x}:{y}", "-f", "rawvideo", "-pix_fmt", "bgr24", "-"]
        with subprocess.Popen(cmd, stdout=subprocess.PIPE) as p:
            while len(buf := p.stdout.read(w * h * 3)) == w * h * 3:
                res = cv2.matchTemplate(white(np.frombuffer(buf, np.uint8).reshape(h, w, 3)), tpl, cv2.TM_CCOEFF_NORMED)
                scores.append(round(float(np.nan_to_num(res).max()), 3))
            assert p.wait() == 0, f"ffmpeg failed on {rec}: a part of a recording is not a scan"
        assert scores, f"no frames read from {rec}"
        write_json(dst, {"rec": rec, "step": STEP, "sec": round(time.time() - t, 1), "scores": scores})
        print(rec, len(scores), "frames", f"{time.time() - t:.0f} s", len(alerts(scores)), "alerts", flush=True)


def found_alerts(rec: str) -> list[dict]:
    return [{"s": s, "e": e} for s, e in alerts(read_json(OUT / f"scan_{rec}.json")["scores"])]


def crop_file(rec: str, al: dict) -> Path:
    return OUT / "crops" / rec / f"{al['s']:06.0f}.jpg"


def read(a) -> None:
    """One crop per alert (its last key frame but one), then the frame model copies the text. Journaled by crop."""
    from check13_safety import run as safety
    safety.OUT, safety.PORT = OUT, PORT  # its server and journal helpers write where the module's OUT points
    x, y, w, h = TEXT
    todo = []
    for rec in a.recs:
        for al in found_alerts(rec):
            dst = crop_file(rec, al)
            if not dst.exists():
                dst.parent.mkdir(parents=True, exist_ok=True)
                # the last key frame of the alert but one: the text is fully shown by then
                at = max(al["s"], al["e"] - 2 * STEP)
                tmp = dst.with_suffix(".tmp.jpg")  # a crop cut short by a crash must not pass for a finished one
                subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(at), "-i", str(rec_path(rec)),
                                "-frames:v", "1", "-vf", f"crop={w}:{h}:{x}:{y}", "-q:v", "2", str(tmp)], check=True)
                tmp.replace(dst)
            todo.append((f"{rec}:{dst.stem}", dst))
    path, done = safety.journal("read", PROMPT, SCHEMA, TEXT, safety.FILES[safety.VLM].name)

    def ask(p: Path) -> dict:
        data = base64.b64encode(p.read_bytes()).decode()
        return safety.ask([{"type": "text", "text": PROMPT},
                           {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + data}}], SCHEMA)

    if any(k not in done for k, _ in todo):
        with safety.server(safety.VLM, vision=True):
            safety.run_calls(path, done, [(k, lambda p=p: ask(p)) for k, p in todo])
    print("read: done,", len(todo), "alerts,", f"{sum(done[k]['sec'] for k, _ in todo):.0f} s of model calls,",
          sum(done[k]["reply"] is None for k, _ in todo), "answers not parsed (such an alert marks nothing)", flush=True)


def texts() -> dict:
    from check13_safety import run as safety
    safety.OUT = OUT
    return safety.journal("read", PROMPT, SCHEMA, TEXT, safety.FILES[safety.VLM].name)[1]


def marked(rec: str, journal: dict) -> tuple[list[dict], list[dict], list[bool]]:
    words, found = load_words(rec), found_alerts(rec)
    for al in found:
        reply = (journal.get(f"{rec}:{crop_file(rec, al).stem}") or {}).get("reply") or {}
        al["text"] = reply.get("text", "")
    return words, found, mark_words(words, found)


def mark(a) -> None:
    journal = texts()
    for rec in a.recs:
        t = time.time()
        words, found, flags = marked(rec, journal)
        rows = speaker_lines(words, flags)
        (OUT / "marked").mkdir(parents=True, exist_ok=True)
        (OUT / "marked" / f"{rec}.jsonl").write_text(
            "".join(json.dumps(r, ensure_ascii=False) + "\n" for r in rows), encoding="utf-8")
        write_json(OUT / f"alerts_{rec}.json", found)
        with_text = [al for al in found if tokens(al["text"])]
        voice = sum(tokens(al["text"]) == VOICE for al in found)
        print(rec, f"alerts {len(found)} ({sum(al['e'] - al['s'] > 12 for al in found)} longer than 12 s), with text "
              f"{len(with_text)}, voice messages {voice}, read out and found "
              f"{sum(al['words'] is not None for al in found)}; donation words {sum(flags)} of {len(words)} "
              f"({sum(flags) / len(words):.1%}); lines {sum(r['speaker'] == 'donation' for r in rows)} of {len(rows)}; "
              f"{time.time() - t:.1f} s")


def check(_a) -> None:
    """control.json: [{"rec", "s", "e", "truth": "donation" | "streamer"}], marked by the session from the frames (docs: "Сверка").
    A line counts as marked when more than half of its words are."""
    control, journal = read_json(OUT / "control.json"), texts()
    by_rec = {rec: marked(rec, journal) for rec in {c["rec"] for c in control}}
    truth = [c["truth"] for c in control]
    assert set(truth) <= {"donation", "streamer"}, set(truth)
    for c in control:  # a line without words would count as "not marked" and flatter the result
        assert share(by_rec[c["rec"]][0], by_rec[c["rec"]][2], c["s"], c["e"]) is not None, c
    for name, flags_of in (("text match", lambda w, f, fl: fl), ("alert on screen", lambda w, f, fl: window_words(w, f))):
        flags = {rec: flags_of(*m) for rec, m in by_rec.items()}
        guess = [(share(by_rec[c["rec"]][0], flags[c["rec"]], c["s"], c["e"]) or 0) > 0.5 for c in control]
        print(name, tally(truth, guess))
        for c, g in zip(control, guess):
            if g != (c["truth"] == "donation"):
                print("  ", c["rec"], c["s"], c["truth"], "-> marked" if g else "-> not marked")


def spread(shares: list[float]) -> dict:
    """How much of a clip is donation words. A donation in a clip does not make the clip bad (the user's
    words of 23.12.2026): the mark is there for the model to know who speaks."""
    return {"clips": len(shares), "none": sum(x == 0 for x in shares), "part": sum(0 < x <= 0.5 for x in shares),
            "over half": sum(0.5 < x <= 0.9 for x in shares), "nearly all": sum(x > 0.9 for x in shares)}


def clips(_a) -> None:
    sheet, journal = read_json(DATA / "check07" / "sheet.json"), texts()
    ratings = read_json(DATA / "check07" / "ratings.json")
    by_rec = {rec: marked(rec, journal) for rec in RECS}
    by_model: dict = {"all": []}
    for c in sheet:
        words, _, flags = by_rec[c["rec"]]
        c["share"] = share(words, flags, c["s"], c["e"]) or 0
        for m in {src["model"] for src in c["sources"]} | {"all"}:
            by_model.setdefault(m, []).append(c["share"])
    for m, shares in sorted(by_model.items()):
        print(m, spread(shares))
    donor = [c for c in sheet if "donor" in (ratings.get(c["id"], {}).get("tags") or [])]
    print("clips with the user's tag `donor`:", len(donor))
    for c in donor:
        print("  ", c["rec"], f"donation words {c['share']:.0%}, the user's mark:", "ok" if ratings[c["id"]].get("ok") else "not ok")
    write_json(OUT / "clips.json", [{"id": c["id"], "rec": c["rec"], "share": round(c["share"], 3)} for c in sheet])


def selftest(_a) -> None:
    assert tokens("Ёж, кто-то — 250 RUB!") == ["еж", "кто", "то", "250", "rub"]
    assert alerts([0, .9, .9, 0, .9, 0, 0, .9]) == [(2, 6), (8, 10), (14, 16)]
    said = tokens("ну вот и всё добрый вечер расскажи пожалуста про новую игру и планы а я пошёл дальше")
    assert match(said, tokens("Добрый вечер! Расскажи пожалуйста про новую игру и планы")) == (4, 12)
    assert match(said, tokens("совсем другой текст про погоду")) is None
    assert match(tokens("да я пошёл спасибо"), tokens("спасибо")) is None  # one short word is not enough to mark anything
    # the streamer talked over the beginning: the part that is heard is marked
    assert match(tokens("ну это ладно и очень хочу увидеть новый уровень да"), tokens(
        "жду завтра только ради одного единственного прохождения победа и очень хочу увидеть новый уровень")) == (3, 8)
    # a stray common piece far away does not stretch the span over the streamer's words
    far = tokens("игра " + "бла " * 30 + "добрый вечер расскажи про игру")
    assert match(far, tokens("добрый вечер расскажи про игру")) == (31, 35), match(far, tokens("добрый вечер расскажи про игру"))
    words = [{"w": f" {w}", "s": i, "e": i + .9} for i, w in enumerate(
        "я говорю. Привет друг как дела у тебя сегодня? Нормально дела".split())]
    found = [{"s": 2, "e": 6, "text": "Привет, друг! Как дела у тебя сегодня?"}]
    flags = mark_words(words, found)
    assert flags == [False] * 2 + [True] * 7 + [False] * 2 and found[0]["words"] == [2, 8], flags
    assert window_words(words, found) == [False] * 2 + [True] * 4 + [False] * 5
    rows = speaker_lines(words, flags)
    assert [(r["speaker"], r["text"]) for r in rows] == [
        ("streamer", "я говорю."), ("donation", "Привет друг как дела у тебя сегодня?"), ("streamer", "Нормально дела")], rows
    assert share(words, flags, 0, 5) == 0.6 and share(words, flags, 100, 200) is None
    assert mark_words(words, [{"s": 2, "e": 6, "text": ""}]) == [False] * 11  # an alert without text marks nothing
    assert spread([0, .2, .5, .7, 1]) == {"clips": 5, "none": 1, "part": 2, "over half": 1, "nearly all": 1}
    assert tally(["donation", "donation", "streamer"], [True, False, True]) == {
        "donations": 2, "streamer": 1, "found": 1, "missed": 1, "wrong": 1}
    print("selftest: ok")


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("selftest", selftest), ("scan", scan), ("read", read), ("mark", mark), ("check", check), ("clips", clips)):
        p = sub.add_parser(name)
        p.set_defaults(fn=fn)
        if name in ("scan", "read", "mark"):
            p.add_argument("recs", nargs="*", default=RECS)
    p = sub.add_parser("template")
    p.set_defaults(fn=template)
    p.add_argument("rec")
    for k in ("t", "x", "y"):
        p.add_argument(k, type=int)
    a = ap.parse_args()
    low_priority()
    a.fn(a)


if __name__ == "__main__":
    main()
