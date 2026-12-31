"""PROBE-4: are the clips worse when the channel has no text about itself. One recording, the third trial run, already rated.

  python -X utf8 tools/stage03/card_probe.py bar LESS "WORDS"   writes the bar down, once and before the run; WORDS: the approval of the user
  python -X utf8 tools/stage03/card_probe.py run       the video card: two selections and the clips of the new moments; again after a stop
  python -X utf8 tools/stage03/card_probe.py serve     the swipe page on http://127.0.0.1:8738, this PC only; Ctrl+C to stop
  python -X utf8 tools/stage03/card_probe.py count     the numbers, only when every clip is rated
  python -X utf8 tools/stage03/card_probe.py selftest  invented data, an imitation of the model, no video card

Three tens: "trial" (the run already rated, with the cards), "card" (the same once more: the selection does not repeat itself exactly) and
"none" (without both cards). Pass 1 does not see the card, so its saved answers serve both; the rest is asked anew. The bar: "none" has at most
LESS good clips fewer than the worse of the two tens with the cards.
A clip with both borders within 2 s of a rated one keeps its mark (SEL-12). Clips refused only because of the blur are rated again: the
question leaves out the frame, the blur and the caption. The trial run is only read; its video is a hard link here, not a copy.
"""
import argparse
import json
import os
import random
import shutil
import signal
import sqlite3
import subprocess
import sys
import time
from contextlib import closing
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools" / "stage02"))
import rate_clips as rc  # noqa: E402  puts stage01 on the path
import select_dozens as sd  # noqa: E402
from common import swipe  # noqa: E402
from common.paths import BASE  # noqa: E402

TRIAL, OUT = BASE.parent / "app-dev" / "trial_3", BASE.parent / "app-dev" / "probe_card"
PORT = 8738  # 8731-8737 are the pages of stage 2 and PROBE-1
ARMS = ("card", "none")
FIRST, DONATIONS = "первый проход", "окна доната"  # kinds of answers.jsonl
QUESTION = "Выложили бы этот момент? Кадр, размытие и подпись не в счёт."


def look(run: Path, sql: str) -> list[tuple]:
    # immutable: not even the -shm file of the trial run is touched
    with closing(sqlite3.connect(f"{(run / 'clipforge.db').as_uri()}?mode=ro{'&immutable=1' if run == TRIAL else ''}", uri=True)) as base:
        return base.execute(sql).fetchall()


def clips(run: Path) -> list[dict]:
    rows = look(run, "SELECT c.id, c.start_s, c.end_s, c.caption, c.video_path FROM clips c JOIN candidates k ON k.id = c.candidate_id ORDER BY k.place")
    return [{"id": cid, "s": s, "e": e, "caption": caption, "video": run / video} for cid, s, e, caption, video in rows]


def rated(items: list[dict], answers: dict) -> list[dict]:
    return [{"s": c["s"], "e": c["e"], "good": answers[c["id"]]["ok"]} for c in items if c["id"] in answers]


def blurred(a: dict) -> bool:
    """Refused, and the only reason given is the blur: that says nothing about the moment."""
    return not a["ok"] and not a["wrong"] and not a["frame"] and any(w in a["other"].lower() for w in ("блюр", "размы"))


def trial_marks() -> list[dict]:
    answers = rc.answers(TRIAL)
    if left := [c["id"] for c in clips(TRIAL) if c["id"] not in answers]:
        raise SystemExit(f"the trial run has clips not rated: {len(left)}")
    return rated(clips(TRIAL), {cid: a for cid, a in answers.items() if not blurred(a)})


def to_rate(*lists: list[dict]) -> list[dict]:
    """The clips without a mark, every moment once: the first list wins."""
    marks, found = trial_marks(), []
    for c in (c for items in lists for c in items):
        if sd.mark(c, marks) == "none" and not any(sd.same(c, x) for x in found):
            found.append(c)
    return found


def bar() -> dict:
    path = OUT / "bar.json"
    got = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}
    if not isinstance(got.get("less"), int) or got["less"] < 0 or not str(got.get("approved") or "").strip():
        raise SystemExit("no bar is written down (bar.json): nothing starts before the user approves it")
    return got


def write_bar(less: int, words: str) -> None:
    if (OUT / "bar.json").exists() or any((OUT / arm).exists() for arm in ARMS):
        raise SystemExit("the bar is written once and before the run")
    if less < 0 or not words.strip():
        raise SystemExit("the bar is a number from 0 and the words of the user")
    OUT.mkdir(parents=True, exist_ok=True)
    swipe.write_json(OUT / "bar.json", {"less": less, "approved": words, "at": time.strftime("%Y-%m-%d %H:%M")})


def saved(path: Path, *kinds: str) -> list[str]:
    return [line for line in path.read_text(encoding="utf-8").splitlines() if json.loads(line)["kind"] in kinds]


def prepare(arm: str) -> Path:
    """A data folder with the recording as it was before the selection. Returns answers.jsonl."""
    [(rec, profile)] = look(TRIAL, "SELECT id, profile_selection FROM recordings")
    own, old = OUT / arm, TRIAL / "recordings" / rec
    if not own.exists():
        part = OUT / f"{arm}.part"
        shutil.rmtree(part, ignore_errors=True)  # a stop halfway; the video in it is one of two links
        new = part / "recordings" / rec
        shutil.copytree(old, new, ignore=shutil.ignore_patterns("video.mp4", "answers.jsonl", "sheets", "subs"))
        os.link(old / "video.mp4", new / "video.mp4")
        (new / "answers.jsonl").write_text("".join(f"{x}\n" for x in saved(old / "answers.jsonl", FIRST, DONATIONS)), encoding="utf-8")
        shutil.copy(TRIAL / "settings.json", part)
        (part / "profile.json").write_text(profile, encoding="utf-8")
        part.rename(own)
    return own / "recordings" / rec / "answers.jsonl"


def select(arm: str, *test: str) -> None:
    answers = prepare(arm)
    known = trial_marks() + (to_rate(clips(OUT / "card")) if arm == "none" else [])
    swipe.write_json(OUT / arm / "known.json", [[k["s"], k["e"]] for k in known])
    print(f"-- {arm}", flush=True)
    code = subprocess.run(["dotnet", "run", "-p:NuGetAudit=false", str(Path(__file__).with_name("card_run.cs")), str(OUT / arm), arm, *test],
                          creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS).returncode
    if code:
        raise SystemExit(f"{arm}: code {code}; the same command goes on")
    before = len(saved(TRIAL / "recordings" / answers.parent.name / "answers.jsonl", FIRST))
    if (now := len(saved(answers, FIRST))) != before:
        raise SystemExit(f"{arm}: pass 1 was asked again ({before} answers, now {now}): the tens differ not only by the card")


def run(*test: str) -> None:
    bar()
    signal.signal(signal.SIGINT, lambda *_: None)  # Ctrl+C is for the program: it stops by itself and says so
    for arm in ARMS:
        select(arm, *test)


def tens() -> dict[str, list[dict]]:
    bar()
    for arm in ARMS:
        if not (OUT / arm / "clipforge.db").exists() or look(OUT / arm, "SELECT 1 FROM steps WHERE state <> 'Done'"):
            raise SystemExit(f"{arm} is not finished: run")
    return {"trial": clips(TRIAL), **{arm: clips(OUT / arm) for arm in ARMS}}


def page(lists: dict[str, list[dict]]) -> dict[str, dict]:
    # last the trial run: of it only the clips with the blur are left, and only if no new selection has the moment
    shown = {c["id"]: c for c in to_rate(lists["card"], lists["none"], lists["trial"])}
    if lost := [cid for cid, c in shown.items() if not c["video"].exists()]:
        raise SystemExit(f"no file of the clips: {lost}")
    order = sorted(shown, key=lambda cid: (shown[cid]["s"], cid))
    random.Random("PROBE-4").shuffle(order)  # the same order at every start, and nothing of where a clip is from
    return {cid: shown[cid] for cid in order}


def cards(shown: dict[str, dict]) -> list[dict]:
    return [{**c, "lines": [[QUESTION, ""], c["lines"][1]]} for c in rc.cards(shown)]


def count() -> list[str]:
    lists = tens()
    shown, answers = page(lists), rc.answers(OUT)
    if left := sum(cid not in answers for cid in shown):
        return [f"clips {len(shown)}, not rated yet {left}: the numbers come when all are rated"]
    marks = trial_marks() + rated(list(shown.values()), answers)
    good = {name: sum(sd.mark(c, marks) == "good" for c in items) for name, items in lists.items()}
    both = lambda a, b: sum(any(sd.same(c, x) for x in lists[b]) for c in lists[a])  # noqa: E731
    lines = [f"{name}: good {good[name]} of {len(items)}" for name, items in lists.items()]
    lines.append(f"the same clips: trial and card {both('card', 'trial')} (how the selection repeats itself), none and trial {both('none', 'trial')}, none and card {both('none', 'card')}")
    for arm in ARMS:
        own = [c for c in lists[arm] if c["id"] in shown]
        lines.append(f"captions, {arm}: bad {sum('caption' in answers[c['id']]['wrong'] for c in own)} of {len(own)} shown, empty {sum(not c['caption'] for c in lists[arm])} of {len(lists[arm])}")
    least = min(good["trial"], good["card"]) - bar()["less"]
    return [*lines, f"the bar, at least {least} good without the cards: {'passed' if good['none'] >= least else 'NOT passed'}; one recording, one channel"]


def selftest() -> None:
    import tempfile
    global TRIAL, OUT
    refused = 0

    def refuses(call, text: str) -> None:
        nonlocal refused
        try:
            call()
        except SystemExit as e:
            assert text in str(e), e
            refused += 1
        else:
            raise AssertionError(f"not refused: {text}")

    with tempfile.TemporaryDirectory() as tmp:
        TRIAL, OUT = Path(tmp) / "trial", Path(tmp) / "out"
        rec = TRIAL / "recordings" / "1"
        (rec / "alerts").mkdir(parents=True)
        (rec / "alerts.json").write_text("[]", encoding="utf-8")
        (rec / "answers.jsonl").write_text("", encoding="utf-8")
        (rec / "chat.txt").write_text("[0:00:01] зритель: ёж", encoding="utf-8")
        (rec / "video.mp4").write_text("video", encoding="utf-8")
        (rec / "transcript.jsonl").write_text("".join(json.dumps({"words": [{"s": n, "e": n + 9, "w": f" ёж {n}."}]}) + "\n" for n in range(0, 600, 10)), encoding="utf-8")
        fake = Path(tmp) / "fake"
        fake.mkdir()
        (fake / "llama-server.cmd").write_text(f'@python "{ROOT / "tests" / "ClipForge.Engine.Tests" / "Llm" / "fake_llama.py"}" "{fake}" %*\r\n', encoding="utf-8")
        (fake / "model.gguf").touch()
        (fake / "words.tsv").write_text("mat\tбяка", encoding="utf-8")
        moment = lambda *found: json.dumps({"clips": [{"start": s, "end": e, "score": 80, "caption": "", "reason": "ёж"} for s, e in found]})  # noqa: E731
        rules = [{"kind": "score", "reply": '{"score": 50, "reason": "ёж"}'}, {"kind": "same_topic", "reply": '{"reason": "", "same_topic": false}'},
                 {"kind": "caption", "has": "Карточка", "reply": '{"caption": "с карточкой"}'}, {"kind": "caption", "reply": '{"caption": ""}'},
                 {"kind": "clips", "has": r"\[0–(.|\n)* 200\.\Z", "reply": moment((0, 39), (60, 99))},
                 {"kind": "clips", "has": r"Карточка(.|\n)* 320\.\Z", "reply": moment((120, 159), (180, 219))},
                 {"kind": "clips", "has": r"Карточка", "reply": moment()},
                 {"kind": "clips", "has": r" 320\.\Z", "reply": moment((120, 159), (240, 279))}, {"kind": "clips", "reply": moment()}]
        (fake / "rules.json").write_text(json.dumps({"rules": rules}), encoding="utf-8")
        swipe.write_json(TRIAL / "settings.json", {"llama_server": str(fake / "llama-server.cmd"), "selection_model": str(fake / "model.gguf"),
                                                   "swear_words": str(fake / "words.tsv")})
        with closing(sqlite3.connect(TRIAL / "clipforge.db")) as base:
            base.execute("CREATE TABLE recordings (id, profile_selection)")
            base.execute("INSERT INTO recordings VALUES ('1', ?)", [json.dumps({"name": "channel_one", "selection_card": "Ёжик", "camera": [[0, 0, 400, 300]]})])
            base.execute("CREATE TABLE candidates (id, place)")
            base.execute("CREATE TABLE clips (id, candidate_id, start_s, end_s, caption, video_path)")
            for n, (cid, s, e) in enumerate((("good", 1, 38), ("blur", 60, 99), ("bad", 300, 339), ("old", 400, 439))):
                base.execute("INSERT INTO candidates VALUES (?, ?)", [n, n + 1])
                base.execute("INSERT INTO clips VALUES (?, ?, ?, ?, 'x', ?)", [cid, n, s, e, f"{cid}.mp4"])
                (TRIAL / f"{cid}.mp4").touch()
            base.commit()
        no = {"ok": False, "wrong": [], "frame": [], "other": ""}
        (TRIAL / "rate_clips").mkdir()
        swipe.write_json(TRIAL / "rate_clips" / "answers.json", {"good": {**no, "ok": True}, "blur": {**no, "other": "Блюр на лице"}, "bad": no,
                                                                 "old": {**no, "other": "размыто"}})
        assert not blurred({**no, "wrong": ["moment"], "other": "блюр"}) and not blurred({**no, "ok": True, "other": "блюр"}) and not blurred(no)

        refuses(run, "no bar")
        assert not OUT.exists()
        refuses(lambda: write_bar(0, " "), "words of the user")
        write_bar(0, "да")
        refuses(lambda: write_bar(5, "да"), "once")
        refuses(count, "not finished")
        # The first start gives the trial run its saved answers; without them pass 1 would be asked anew, and that is refused.
        refuses(lambda: select("card", "selftest"), "pass 1 was asked again")
        shutil.copy(OUT / "card" / "recordings" / "1" / "answers.jsonl", rec)
        shutil.rmtree(OUT / "card")
        (fake / "requests.jsonl").unlink()
        before = {p: p.read_bytes() for p in TRIAL.rglob("*") if p.is_file()}
        run("selftest")
        assert before == {p: p.read_bytes() for p in TRIAL.rglob("*") if p.is_file()}, "the trial run was changed"
        asked = [json.loads(x) for x in (fake / "requests.jsonl").read_text(encoding="utf-8").splitlines()]
        assert {r["kind"] for r in asked} == {"clips", "caption"}, "pass 1 is not asked, pass 2 is, though its answers were saved"
        texts = [r["body"]["messages"][1]["content"] for r in asked if r["kind"] == "clips"]
        assert 2 * sum("Карточка канала:\nЁжик" in t for t in texts) == len(texts) and sum("Карточка" in t for t in texts) * 2 == len(texts)

        lists = tens()
        assert {k: sorted(c["s"] for c in v) for k, v in lists.items()} == {"trial": [1, 60, 300, 400], "card": [0, 60, 120, 180], "none": [0, 60, 120, 240]}
        # not made: 0 is rated, in "none" also 60 and 120, which "card" has made
        assert [sorted(c["s"] for c in lists[arm] if c["video"].exists()) for arm in ARMS] == [[60, 120, 180], [240]]
        shown = page(lists)
        assert sorted(c["s"] for c in shown.values()) == [60, 120, 180, 240, 400] and list(shown) == list(page(tens()))
        text = json.dumps(cards(shown), ensure_ascii=False)
        assert QUESTION in text and not any(w in text for w in ("trial", "none", "video_path", "80")), text
        by = {c["s"]: cid for cid, c in shown.items()}
        for s, ok, wrong in ((60, True, []), (120, False, []), (180, True, ["caption"]), (240, False, ["caption"])):
            rc.save(OUT, by[s], {"ok": ok, "wrong": wrong})
        assert count() == ["clips 5, not rated yet 1: the numbers come when all are rated"]
        rc.save(OUT, by[400], {"ok": False})
        assert count() == ["trial: good 2 of 4", "card: good 3 of 4", "none: good 2 of 4",
                           "the same clips: trial and card 2 (how the selection repeats itself), none and trial 2, none and card 3",
                           "captions, card: bad 1 of 3 shown, empty 0 of 4", "captions, none: bad 1 of 1 shown, empty 4 of 4",
                           "the bar, at least 2 good without the cards: passed; one recording, one channel"], count()
        rc.save(OUT, by[60], {"ok": False})
        rc.save(OUT, by[400], {"ok": True})
        assert count()[-1].startswith("the bar, at least 2 good without the cards: NOT passed"), count()
    print(f"selftest ok, refused {refused}")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    new = sub.add_parser("bar")
    new.add_argument("less", type=int)
    new.add_argument("words")
    for name in ("run", "serve", "count", "selftest"):
        sub.add_parser(name)
    a = ap.parse_args()
    if a.cmd == "bar":
        write_bar(a.less, a.words)
    elif a.cmd == "run":
        run()
    elif a.cmd == "count":
        print("\n".join(count()))
    elif a.cmd == "selftest":
        selftest()
    else:
        found = page(tens())
        print(f"clips to rate: {len(found)}")
        swipe.serve(PORT, rc.FORM, lambda: cards(found), lambda: rc.answers(OUT), lambda cid, ans: rc.save(OUT, cid, ans), lambda cid: found[cid]["video"])
