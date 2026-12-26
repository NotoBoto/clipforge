"""SEL-12, step 1: the selection in C# against the Python of stage 1, without the video card.

  python tools/stage02/select_compare.py          the five recordings of К1 and the run of 25.12.2026 -> a table
  python tools/stage02/select_compare.py example  the invented example -> tests/.../Fixtures/select_example.json

Python: "find" of stage01/check07_moments/run.py as it is at 2259e5a; only the server is replaced, by the saved
replies. What it asked and the clips it made go to a case file, and the test SelectionCaseTests does the same in C#
and compares. Case files hold speech: they live in a temporary folder and are deleted. Only numbers are printed.
"""
import argparse
import contextlib
import io
import json
import os
import subprocess
import sys
import tempfile
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SOURCE = "2259e5a"  # the commit named in SEL-12
sys.dont_write_bytecode = True
sys.path.insert(0, str(ROOT / "stage01" / "check07_moments"))
import captions_varied as cv  # noqa: E402
import run as r  # noqa: E402

DATA7 = r.DATA / "check07"
FIXTURE = ROOT / "tests" / "ClipForge.Engine.Tests" / "Fixtures" / "select_example.json"
KINDS = {json.dumps(r.SCHEMA1): "p1", json.dumps(r.SCHEMA2): "p2", json.dumps(r.SCHEMA3): "p3", json.dumps(r.RECAP_SCHEMA): "cap"}


def case(name: str, transcript: Path, marked: Path, chat: Path, card: Path, replies: dict, min_len: float,
         caption_card: str = "", clips=()) -> dict:
    """replies: "p1" and "p2" - lists in the order of asking, "p3" - {(borders of the pair): reply}.
    clips: (start, end) of the clips to ask captions for, with a card of their own."""
    systems, rows, now = [], [], {"i": None}
    queue = {k: iter(replies[k]) for k in ("p1", "p2")}

    def chat_call(messages, max_tokens, response_format):
        schema = response_format["json_schema"]["schema"]
        kind = KINDS[json.dumps(schema)]
        if kind == "cap":  # the old question about a joined clip: not carried over
            reply = '{"caption": ""}'
        else:
            reply = replies["p3"][now["i"]] if kind == "p3" else next(queue[kind])
            system, user = (m["content"] for m in messages)
            if system not in systems:
                systems.append(system)
            rows.append({"k": kind, "i": now["i"] if kind == "p3" else None, "system": systems.index(system), "user": user,
                         "schema": json.dumps(schema, ensure_ascii=False), "max_tokens": max_tokens, "reply": reply})
        return {"choices": [{"message": {"content": reply}}], "usage": {}}

    def once(kind, i, _rows, _log, call):
        now["i"] = tuple(i)
        return call()[0]

    with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()), mock.patch.multiple(
            r, OUT=Path(tmp), PARALLEL=1, chat=chat_call, once=once, gpu_mib=lambda: None, start_server=lambda *_: (mock.Mock(), 0)):
        r.find(argparse.Namespace(rec="rec", model="qwen3.5-9b", run="B2d", transcript=str(transcript), limit=0, ngl=0, dry=False,
                                  min_len=min_len, card=str(card), donations=str(marked), chat=str(chat), voices=None, out=None))
        done = json.loads((Path(tmp) / "rec" / "B2d__qwen3.5-9b.json").read_text(encoding="utf-8"))
    assert not any(list(q) for q in queue.values()), f"{name}: saved replies are left over"
    words = r.read_words(transcript, 0, marked)
    segs = r.relines(words)
    keep = ("s", "e", "score", "reason", "window")
    return {
        "name": name, "min_len": min_len, "card": r.card_top(card), "chat": chat.read_text(encoding="utf-8"),
        "words": [[w["s"], w["e"], w["w"], w.get("speaker") == "donation"] for w in words],
        "systems": systems, "requests": rows,
        "unparsed": done["run"]["unparsed"]["p2"], "dropped": done["run"]["unparsed"]["p2_clips_dropped"],
        "clips": [{**{k: c[k] for k in keep}, "parts": [[p["s"], p["e"]] for p in c.get("parts", [])]} for c in done["clips"]],
        "caption_system": cv.SYSTEMS["own"], "caption_card": caption_card, "captions": [
            {"s": s, "e": e, "user": r.recap_user(caption_card, "\n".join(r.said(g) for g in segs if s - 0.01 <= g["s"] < e - 0.01))}
            for s, e in clips]}


def saved(name: str, rec: str, run: Path, base: Path, chat: Path, topics: Path | None, clips: list) -> dict:
    """A saved run; Python must first make the saved clips from the saved replies itself."""
    rows = r.read_journal(run.with_suffix(".calls.jsonl"))
    replies = {k: [x["reply"] for x in rows if x["k"] == k] for k in ("p1", "p2")}
    replies["p3"] = {tuple(x["i"]): x["reply"] for x in (r.read_journal(topics) if topics else rows) if x["k"] == "p3"}
    old = json.loads(run.read_text(encoding="utf-8"))
    out = case(name, base / "check06" / "transcripts" / f"{rec}__{r.ASR}.jsonl", base / "check15" / "marked" / f"{rec}.jsonl", chat,
               r.CARD, replies, old["run"]["min_len"], r.card_top(cv.CARD), clips)
    flat = lambda cs, key: sorted(tuple(p) if key else (p["s"], p["e"]) for c in cs for p in (c.get("parts") or [[c["s"], c["e"]] if key else c]))  # noqa: E731
    assert flat(out["clips"], True) == flat(old["clips"], False), f"{name}: Python itself does not repeat the saved clips"
    return out


def one_run(n: int, clips: list, questions: dict) -> dict:
    """The case of К1-З<n>; 0 - the run of 25.12.2026."""
    if n == 0:
        speed = r.DATA / "speed_2512"
        return saved("З1, 25.12.2026", "К1-З1", speed / "check07" / "К1-З1" / "B2d__qwen3.5-9b.json", speed,
                     speed / "check03" / "К1-З1" / "К1-З1_chat_d1.txt", None, [])
    rec = f"К1-З{n}"
    folder = DATA7 / ("fresh_2412" if n == 5 else "chat_2412")
    chat = folder / f"{rec}_chat_before3h.txt" if n == 5 else r.DATA / "check03" / rec / f"{rec}_chat_d1.txt"
    own = [c for c in clips if c["rec"] == rec]
    out = saved(f"З{n}, B2d", rec, folder / rec / "B2d__qwen3.5-9b.json", r.DATA, chat,
                DATA7 / "join_topic_2412" / f"{rec}__qwen3.5-9b.calls.jsonl", [(c["s"], c["e"]) for c in own])
    for c, x in zip(own, out["captions"], strict=True):
        assert (out["caption_system"], x["user"]) == questions[f"own|{c['id']}"], "a caption question is not that of the probe"
    return out


def real() -> list[dict]:
    questions = cv.ready()  # stops if they are not the 21 questions of the probe
    assert not cv.cp.left(r.read_journal(cv.JOURNAL), cv.keys(questions)), "the saved replies are to other questions"
    clips = cv.clips()
    with ProcessPoolExecutor(3) as pool:  # the recordings do not depend on each other; the user works on the same PC
        return list(pool.map(one_run, (1, 2, 3, 4, 5, 0), [clips] * 6, [questions] * 6))


def example() -> dict:
    """Everything is invented. A phrase every 5 s, silence at 400-470, a donation, a burst with laughter, equal scores,
    a pair of one topic, a clip too short, a clip over 180 s, an overlap, a reply that is not JSON."""
    words = [{"s": t + k * 1.1, "e": t + k * 1.1 + (0.9 if t % 20 else 1.0), "w": f" {w}"} for t in [x + 0.5 for x in range(0, 700, 5)]
             if not 400 < t < 470 for k, w in enumerate(("Ёжик", "нашёл", f"гриб{t:.0f}" + "." * (t % 15 == 0.5)))]
    donations = [{"s": 100.5, "e": 108.6, "text": "", "speaker": "donation"}, {"s": 300.5, "e": 303.6, "text": "", "speaker": "streamer"}]
    chat = [f"[0:{t // 60:02}:{t % 60:02}] зритель: {'ахаха 😂' if k % 3 == 0 and t == 225 else 'мимо 😀'}"
            for t in range(0, 700, 15) for k in range({225: 23, 510: 12, 600: 9}.get(t, 5))]
    clip = lambda s, e, score: {"start": s, "end": e, "score": score, "caption": "«Ёжик».", "reason": f" причина {s} "}  # noqa: E731
    second = [[clip(361, 900, 60)], [clip(200, 230, 85), clip(215, 260, 80)], None, [clip(240, 280.4, 85), clip(300, 310, 90)],
              [clip(606, 640, 90), clip(560, 600.4, 85)]]
    scores = [40, 85, 20, 85, 60, 85, 10, 85, 30, 50, 85, 15]
    replies = {"p1": [f'<think>{{}}</think>{{"score": {scores[n]}, "reason": "причина {n}"}}' for n in range(12)],
               "p2": [json.dumps({"clips": x}, ensure_ascii=False) if x is not None else "не знаю" for x in second], "p3": Pairs()}
    with tempfile.TemporaryDirectory() as tmp:
        t, m, c, card = (Path(tmp) / n for n in ("t.jsonl", "m.jsonl", "c.txt", "card.md"))
        t.write_text(json.dumps({"words": [{**w, "s": round(w["s"], 2), "e": round(w["e"], 2)} for w in words]}), encoding="utf-8")
        m.write_text("\n".join(map(json.dumps, donations)), encoding="utf-8")
        c.write_text("\n".join(chat), encoding="utf-8")
        card.write_text("Стример рассказывает о ежах.\n---\nзаметки", encoding="utf-8")
        out = case("example", t, m, c, card, replies, 20, "Ёжик любит грибы.", [(90.5, 118.6)])
    assert any(x["parts"] for x in out["clips"]) and out["unparsed"] and out["dropped"], "the example has lost a case"
    return out


class Pairs(dict):
    """The invented answer about any pair: one topic."""
    def __missing__(self, _key):
        return '{"reason": "та же история", "same_topic": true}'


def compare(cases: list[dict]) -> None:
    with tempfile.TemporaryDirectory() as tmp:
        for n, c in enumerate(cases):
            (Path(tmp) / f"{n}.json").write_text(json.dumps(c, ensure_ascii=False), encoding="utf-8")
        run = subprocess.run(["dotnet", "test", str(ROOT / "tests" / "ClipForge.Engine.Tests"), "--filter", "FullyQualifiedName~SelectionCaseTests"],
                             env={**os.environ, "CLIPFORGE_SELECT_CASES": tmp}, capture_output=True, text=True, encoding="utf-8", errors="replace")
        table = Path(tmp) / "result.txt"
        print(table.read_text(encoding="utf-8") if table.exists() else run.stdout[-3000:])
        print("the test", "passed" if run.returncode == 0 else "FAILED")
    sys.exit(run.returncode)


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("what", nargs="?", choices=("real", "example"), default="real")
    what = ap.parse_args().what
    if subprocess.run(["git", "diff", "--quiet", SOURCE, "--", "stage01"], cwd=ROOT).returncode:
        sys.exit(f"stage01 is not as at {SOURCE}")
    if what == "example":
        rows = (f"{json.dumps(k)}: {json.dumps(v, ensure_ascii=False)}" for k, v in example().items())
        FIXTURE.write_text("{\n" + ",\n".join(rows) + "\n}\n", encoding="utf-8", newline="\n")
    else:
        compare(real())
