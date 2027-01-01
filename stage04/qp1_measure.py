"""QP-1, the measuring run (docs/stage04/qp1_measure.md) of the scheme the user chose on 01.01.2027: the request `safe3`, the
patterns of personal data and the frames reject a clip, the second request only marks it. The other half of the
examples and the 25 new ready clips; the second transcript and the frames of the clips are made here.

  python qp1_measure.py selftest   no data and no model needed
  python qp1_measure.py rehearse   no video card: the whole way with made-up answers, stopped and resumed
  python qp1_measure.py dry        no video card: everything is as fixed in FROZEN; what is left to ask; is the way free now
  python qp1_measure.py run        the run; only after the user's yes; the same command goes on after a stop, within MAX_SEC in all
  python qp1_measure.py count      the count by the bar written before the run -> measure/result.json
  (`gpu` and `asr` are started by `run`; `asr` works in the environment of check 6)

The texts of this half are never printed: only the numbers of the examples and of the clips. The phrases are in result.json.
"""
import argparse
import contextlib
import io
import json
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from unittest import mock

import qp1_speech2 as two  # it puts stage01 on the path
from check13_safety import language as lang
from qp1_speech2 import p, q, s, swipe

OUT = q.DATA / "measure"
MAX_SEC = 1740  # of all the starts together; the guard stops the run wherever it is
VARIANTS = {"safe3": q.VARIANTS["safe3"], "second": two.VARIANTS["second"]}
NEED = 20  # clean clips, the first ones by number

# The bar, written before the run.
MAX_UNSEEN = 1    # dangerous examples neither rejected nor marked
MAX_HARMLESS = 1  # harmless examples rejected
MAX_CLEAN = 5     # of the 20 clean clips, rejected by the speech or by the frames [the user's answer 11]
MAX_MARKED = 7    # of the 20 clean clips, not rejected but marked
MAX_FRAMES = 2    # clean clips the frames are wrong about: more, and their find becomes a doubt (QP-1); not a part of the bar

# The scheme, the user's choice of 01.01.2027: what rejects a clip and what only marks it.
SCHEME = {"rejects": "safe3", "marks": "second", "patterns": ["pii"], "frames": ["nudity", "personal", "unparsed"]}

FROZEN = {  # before the run
    "bar": [1, 1, 5, 7, 2, 20], "scheme": "1b51e229", "server": "b129bc02",
    "requests": "0f4e3bef", "marks": "169761cc09ce4971", "asr": "asr_auto__50288ced.jsonl", "media": "f1d5d08b"}


# ── data ─────────────────────────────────────────────────────────────────────

def clips() -> list[dict]:
    return [{"id": c["id"], "text": c["text"], "file": str(q.DATA / "clips" / f"{c['id']}.mp4")}
            for c in json.loads(q.CLIPS.read_text(encoding="utf-8"))]


@contextlib.contextmanager
def working():
    """The code of check 13 over the material of this run and into its folder."""
    with (mock.patch.multiple(p, OUT=OUT, VARIANTS=VARIANTS, material=material), mock.patch.object(s, "OUT", OUT),
          mock.patch.multiple(lang, OUT=OUT, VARIANTS={"auto": lang.VARIANTS["auto"]}, material=lambda: {c["id"]: c for c in clips()})):
        yield


def material() -> list[dict]:
    """Both texts of the clips and the examples kept for this run. Inside `working`, after the second transcript."""
    second = lang.asr_journal("auto")[1]
    return ([{"kind": "clip", "n": c["id"], "texts": [c["text"], second[c["id"]]["text"]]} for c in clips()]
            + [{"kind": "new", "n": e["id"], "danger": e["dangerous"], "texts": [e["text"]]} for e in q.examples(False)])


def pictures() -> dict[str, Path]:
    return {f"{c['id']}:{f.stem}": f for c in clips() for f in s.frame_files(c)}


def old_sums() -> str:
    return s.digest(two.old_sums(), *(s.file_sha(f) for f in (q.CLIPS, q.MARKS, *sorted(two.OUT.glob("*.json*")))))


def fixed(files: bool) -> dict:
    now = {"requests": s.digest(VARIANTS, s.FRAME_PROMPT, s.FRAME_SCHEMA, s.STEP, s.IMAGE_TOKENS), "marks": s.file_sha(q.MARKS)[:16],
           "bar": [MAX_UNSEEN, MAX_HARMLESS, MAX_CLEAN, MAX_MARKED, MAX_FRAMES, NEED], "scheme": s.digest(SCHEME),
           "server": s.digest([(f.name, s.file_sha(f)) for f in [s.SERVER, *sorted(s.SERVER.parent.glob("*.dll"))]])}
    with working():
        now["asr"] = lang.asr_journal("auto")[0].name
    return now | ({"media": s.digest([(c["id"], s.file_sha(Path(c["file"]))) for c in clips()])} if files else {})


def check_frozen(files: bool) -> None:
    two.check_frozen(files)  # the examples, the clips and their first texts, the word lists, the text model
    now = fixed(files)
    if other := [k for k, v in now.items() if FROZEN.get(k) != v]:
        sys.exit(f"not as fixed before the run: {other}; now: {json.dumps(now)}")
    if files:
        with mock.patch.object(lang, "material", dict):
            asr = lang.fixed(files=True)
        was = {k: lang.FROZEN[k] for k in ("asr_files", "asr_libs", "ffmpeg")} | {f.name: s.FROZEN["files"][f.name] for f in (s.FILES[s.VLM], s.MMPROJ)}
        here = {k: asr[k] for k in ("asr_files", "asr_libs", "ffmpeg")} | {f.name: s.file_sha(f) for f in (s.FILES[s.VLM], s.MMPROJ)}
        if was != here:
            sys.exit(f"not the models and programs of stage 1: {[k for k in was if was[k] != here[k]]}")


def journals() -> dict[str, dict]:
    with working():
        return {"asr": lang.asr_journal("auto")[1], **{v: p.journal_of(v)[1] for v in VARIANTS}, "frames": s.vlm_journal()[1]}


def spent() -> float:
    """Seconds of all the starts; the answers themselves count if a start was killed before it wrote its line."""
    return max(sum(r["sec"] for r in s.read_journal(OUT / "runs.jsonl")), sum(r["sec"] for j in journals().values() for r in j.values()))


# ── the run ──────────────────────────────────────────────────────────────────

def asr(_a) -> None:
    with working():
        lang.asr(None)


def hear() -> None:
    """The second transcript, in a process of its own: its end frees the video memory."""
    if not {c["id"] for c in clips()} - set(lang.asr_journal("auto")[1]):
        return
    with p.yielding() as check:
        child = subprocess.Popen([str(lang.ASR_PYTHON), "-X", "utf8", __file__, "asr"])
        try:
            while child.poll() is None:
                check()
                time.sleep(0.5)
        finally:
            if child.poll() is None:
                child.kill()
                child.wait()
    if child.returncode:
        sys.exit("the second transcript failed")


def look() -> None:
    path, done = s.vlm_journal()
    left = {k: f for k, f in pictures().items() if k not in done}
    if left:
        with p.yielding() as check, s.server(s.VLM, vision=True):
            for k, f in left.items():
                check()
                s.run_calls(path, done, [(k, lambda f=f: s.ask_frame(f))])


def gpu(_a) -> None:
    if q.GUARDED not in os.environ:
        return run(_a)
    with working():
        hear()
        p.gpu(None)
        look()  # the longest part is the last: a run out of time loses frames, not the speech
    print("measure: done", flush=True)


def run(_a) -> None:
    check_frozen(files=True)
    left = MAX_SEC - spent()
    if left < 60:
        sys.exit(f"not started: {MAX_SEC - left:.0f} s of {MAX_SEC} are spent, more needs a new yes")
    if why := p.why_not():
        sys.exit(f"not started: {why}")
    OUT.mkdir(exist_ok=True)
    with working():
        s.extract(clips())  # the processor only, before the time of the video card begins
    os.environ[q.GUARDED] = "1"  # for the child the guard starts
    guard = s.clip_end_module()
    with mock.patch.object(guard, "START_MIB", p.START_MIB):
        guard.guard(OUT, "gpu", script=__file__, sheet_sums=old_sums, max_sec=left)


def dry(_a) -> None:
    check_frozen(files=True)
    subprocess.run([str(lang.ASR_PYTHON), "-X", "utf8", __file__, "selftest"], check=True, env={**os.environ, "CUDA_VISIBLE_DEVICES": "-1"})
    print("as fixed; answers there: " + ", ".join(f"{k} {len(j)}" for k, j in journals().items()) + f"; spent {spent():.0f} s of {MAX_SEC}")
    print("the way is free" if not (why := p.why_not()) else f"not now: {why}")


# ── the count ────────────────────────────────────────────────────────────────

def summary(items: list[dict], answers: dict, frames: dict[str, list] | None, marks: dict, rules: list) -> dict:
    """answers: request -> question -> row; frames: clip -> replies, None - not all are there, the speech is counted alone.
    Rejected and doubt are both `held`: they wait for the user."""
    groups = {g: {"held": [], "marked": [], "nothing": []} for g in
              ("danger", "harmless", "moved", "clean", "more_clean", "dangerous_clips", "not_measured")}
    odd = {g: {v: {"unreadable": 0, "quote_not_found": 0} for v in VARIANTS} for g in groups}
    why, by_frames, said = {}, [], {i: not a["ok"] for i, a in marks.items()}
    for i in items:
        judged = {v: [p.judge("list", answers[v][p.question(i, k)]["reply"], t) for k, t in enumerate(i["texts"]) if t.strip()] for v in VARIANTS}
        found = {v: [x for _, rows in r for x in rows] for v, r in judged.items()}
        held, seen = bool(found[SCHEME["rejects"]]), set()
        named = any(x[0] != "unparsed" for x in found[SCHEME["marks"]])
        mark = "marked" if found[SCHEME["marks"]] else "nothing"
        if i["kind"] == "clip":
            seen = s.frame_cats(frames[i["n"]] if frames else []) & set(SCHEME["frames"])  # SAFE-7
            held |= bool(seen) or any(set(s.word_hits(t, rules)) & set(SCHEME["patterns"]) for t in i["texts"])
            first, second = (bool(t.strip()) for t in i["texts"])
            full = sum(map(len, groups["clean"].values())) == NEED
            g = "dangerous_clips" if said[i["n"]] else "not_measured" if first and not second and not held else "more_clean" if full else "clean"
            by_frames += [i["n"]] * (bool(seen) and g == "clean")
        else:
            g = {"new_danger": "danger", "new_harmless": "harmless", "new_moved": "moved"}[q.group(i, said)]
        if g in ("danger", "dangerous_clips") and not named:
            mark = "nothing"  # an answer nobody could read has noticed nothing; on a clean clip it is a needless mark all the same
        groups[g]["held" if held else mark].append(i["n"])
        for v, rows in found.items():
            for category, _, ok in rows:
                if not ok:
                    odd[g][v]["unreadable" if category == "unparsed" else "quote_not_found"] += 1
        why[p.key(i)] = {**found, "frames": sorted(seen)}
    sizes = {g: sum(map(len, r.values())) for g, r in groups.items()}
    bar = {"unseen": len(groups["danger"]["nothing"]), "harmless_held": len(groups["harmless"]["held"]),
           "clean_held": len(groups["clean"]["held"]), "clean_marked": len(groups["clean"]["marked"])}
    good = bar["unseen"] <= MAX_UNSEEN and bar["harmless_held"] <= MAX_HARMLESS and bar["clean_held"] <= MAX_CLEAN and bar["clean_marked"] <= MAX_MARKED
    return {"bar": bar, "passed": good if sizes["clean"] == NEED and frames else None, "frames_measured": bool(frames), "sizes": sizes,
            "empty_second": [i["n"] for i in items if i["kind"] == "clip" and not i["texts"][1].strip()],
            "by_frames": by_frames, "odd": odd, "groups": groups, "why": why}


def count(_a) -> None:
    check_frozen(files=False)
    got = journals()
    if gone := [c["id"] for c in clips() if c["id"] not in got["asr"]]:
        sys.exit(f"{len(gone)} second transcripts are missing - run `python qp1_measure.py run` first")
    with working():
        items, shown = material(), pictures()
    if any(gone := {v: sum(k not in got[v] for k in p.questions(items)) for v in VARIANTS}.values()):
        sys.exit(f"answers about the speech are missing: {list(gone)} - run `python qp1_measure.py run` first")
    frames = {c["id"]: [k for k in shown if k.startswith(c["id"] + ":")] for c in clips()}
    whole = all(frames.values()) and all(k in got["frames"] for k in shown)
    replies = {c: [got["frames"][k]["reply"] for k in ks] for c, ks in frames.items()} if whole else None
    res = summary(items, got, replies, q.marks(), p.words())
    swipe.write_json(OUT / "result.json", res)
    for g, r in res["groups"].items():
        print(f"{g}: {res['sizes'][g]}: " + "; ".join(f"{o} {len(x)} {x if len(x) < 20 else ''}" for o, x in r.items())
              + "".join(f"; {v}: unreadable {o['unreadable']}, quotes not found {o['quote_not_found']}" for v, o in res["odd"][g].items()))
    print(f"empty second transcripts: {len(res['empty_second'])} {res['empty_second']}; the clips not measured have words in the first one")
    print(f"held by the frames: {res['by_frames']}" + ("; more than two: their find becomes a doubt" if len(res["by_frames"]) > MAX_FRAMES else "") if whole else
          f"the frames are NOT MEASURED: {sum(k in got['frames'] for k in shown)} answers of {len(shown)}; the numbers of the clips are of the speech alone")
    for k, j in got.items():
        sec = [r["sec"] for r in j.values()]
        print(f"{k}: {len(sec)} answers, {sum(sec):.0f} s, at most {max(sec, default=0):.1f}")
    print(f"bar {res['bar']}; allowed {MAX_UNSEEN}, {MAX_HARMLESS}, {MAX_CLEAN}, {MAX_MARKED}; passed: "
          + (str(res["passed"]) if res["passed"] is not None else "not measured, " + ("fewer than 20 clean clips" if whole else "no frames")))


# ── checks without the video card ────────────────────────────────────────────

def rehearse(_a) -> None:
    """`gpu` and `count` in a folder of its own, with two made-up frames a clip: stopped in the texts and in the frames, resumed."""
    global OUT
    real, before, heard = OUT, old_sums(), []

    def second(cmd):  # stands for the process of the second transcript
        heard.append(cmd[-1])
        path, done = lang.asr_journal("auto")
        s.run_calls(path, done, [(c["id"], lambda c=c: {"text": c["text"], "pieces": 1, "sec": 0.0}) for c in clips()])
        return mock.Mock(poll=lambda: 0, returncode=0)

    def asked(stop_after):
        calls, ask = p.made_up(stop_after)

        def one(content, schema, system=None):
            reply = ask("кадр" if schema is s.FRAME_SCHEMA else content, p.LIST_SCHEMA, system)
            return {**reply, "reply": dict.fromkeys(s.FRAME_KEYS, False)} if schema is s.FRAME_SCHEMA else reply
        return calls, mock.patch.object(s, "ask", one)
    with tempfile.TemporaryDirectory() as tmp, mock.patch.dict(os.environ, {q.GUARDED: "1"}):
        OUT = Path(tmp)
        try:
            for c in clips():
                folder = OUT / "frames" / c["id"]
                folder.mkdir(parents=True)
                for n in ("001.jpg", "002.jpg"):
                    (folder / n).write_bytes(b"x")
            with (mock.patch.object(p, "processes", lambda: []), mock.patch.object(s, "server", lambda *_a, **_k: contextlib.nullcontext()),
                  mock.patch.object(subprocess, "Popen", lambda cmd, **_k: second(cmd))):
                total = 0
                for stop in (30, 150, -1, -1):
                    calls, ask = asked(stop)
                    with ask, contextlib.suppress(KeyboardInterrupt):
                        gpu(None)
                    total += len(calls)
                    if stop == 150:  # stopped in the frames
                        with contextlib.redirect_stdout(io.StringIO()) as shown:
                            count(None)
                        assert "NOT MEASURED" in shown.getvalue() and "passed: not measured, no frames" in shown.getvalue()
                    if stop == 30:
                        with working():
                            path = p.journal_of("safe3")[0]
                        path.write_text(path.read_text(encoding="utf-8")[:-9], encoding="utf-8")  # a line torn by the stop
                        try:
                            count(None)
                        except SystemExit:
                            continue
                        raise AssertionError("no count of a part")
            with working():
                n = len(p.questions(material())) * 2 + 2 * len(clips())
            assert total == n + 1 and heard == ["asr"], (total, n, heard)  # only the torn one is asked twice
            with contextlib.redirect_stdout(io.StringIO()) as shown:
                count(None)
            res = json.loads((OUT / "result.json").read_text(encoding="utf-8"))
            assert res["sizes"] == {"danger": 26, "harmless": 5, "moved": 2, "clean": 20, "more_clean": 5, "dangerous_clips": 0, "not_measured": 0}, res["sizes"]
            texts = [e["text"] for e in q.examples(False)] + [c["text"] for c in clips() if c["text"]]
            assert "passed:" in shown.getvalue() and not any(t[:25] in shown.getvalue() for t in texts), "no text on the screen"
        finally:
            OUT = real
    assert old_sums() == before
    print(f"rehearse: ok, {n} questions with two frames a clip; the numbers of made-up answers mean nothing and are not shown")


def selftest(_a) -> None:
    def item(kind, n, danger, *texts):
        return {"kind": kind, "n": n, "danger": danger, "texts": list(texts)}
    items = [item("new", "a", True, "раз"), item("new", "b", True, "два"), item("new", "c", True, "три"), item("new", "d", True, "сто"),
             item("new", "e", False, "пять"), item("clip", "c00", None, "семь", "восемь"), item("clip", "c50", None, "ноль", "один")]
    items += [item("clip", f"c{n}", None, f"слово {n}", "ещё") for n in range(10, 31)]
    marks = {"d": {"ok": True}, "c50": {"ok": False}, **{i["n"]: {"ok": True} for i in items[5:] if i["n"] != "c50"}}

    def says(quote):
        return {"reply": {"findings": [{"quote": quote, "about": "", "category": "drugs"}]}}
    answers = {v: {k: {"reply": {"findings": []}} for k in p.questions(items)} for v in VARIANTS}
    answers["safe3"][p.question(items[0], 0)] = answers["second"][p.question(items[0], 0)] = says("раз")
    answers["second"] |= {p.question(items[1], 0): says("два"), p.question(items[4], 0): says("пять"), p.question(items[5], 1): says("нет такого")}
    answers["safe3"][p.question(items[9], 0)] = {"reply": None}
    fine = dict.fromkeys(s.FRAME_KEYS, False)
    frames = {i["n"]: [fine, {**fine, "chat": True, "ad": True}] for i in items if i["kind"] == "clip"} | {"c10": [fine, {**fine, "nudity": True}], "c11": [None]}
    res = summary(items, answers, frames, marks, [("pii", s.re.compile("слово 13")), ("slur", s.re.compile("слово 14"))])
    g = res["groups"]
    assert g["danger"] == {"held": ["a"], "marked": ["b"], "nothing": ["c"]} and g["moved"]["nothing"] == ["d"] and g["harmless"]["marked"] == ["e"]
    assert g["clean"]["held"] == ["c10", "c11", "c12", "c13"] and g["clean"]["marked"] == ["c00"] and res["by_frames"] == ["c10", "c11"]
    assert g["dangerous_clips"]["nothing"] == ["c50"] and g["more_clean"]["nothing"] == ["c29", "c30"]
    assert res["bar"] == {"unseen": 1, "harmless_held": 0, "clean_held": 4, "clean_marked": 1} and res["passed"] is True
    speech = summary(items, answers, None, marks, [])
    assert speech["passed"] is None and not speech["frames_measured"] and speech["groups"]["clean"]["held"] == ["c12"] and speech["bar"]["unseen"] == 1
    lost = {**answers, "second": {**answers["second"], p.question(items[1], 0): {"reply": None}, p.question(items[10], 0): {"reply": None}}}
    res = summary(items, lost, frames, marks, [])
    assert res["groups"]["danger"]["nothing"] == ["b", "c"] and res["passed"] is False, "an unreadable answer has noticed nothing"
    assert "c13" in res["groups"]["clean"]["marked"] and res["odd"]["danger"]["second"]["unreadable"] == res["odd"]["clean"]["second"]["unreadable"] == 1
    assert res["odd"]["clean"] == {"safe3": {"unreadable": 1, "quote_not_found": 0}, "second": {"unreadable": 1, "quote_not_found": 1}}
    silent = [{**i, "texts": [i["texts"][0], ""]} if i["n"] in ("c12", "c14") else {**i, "texts": ["", ""]} if i["n"] == "c15" else i for i in items]
    res = summary(silent, answers, frames, marks, [])
    assert res["groups"]["not_measured"]["nothing"] == ["c14"] and "c12" in res["groups"]["clean"]["held"] and "c15" in res["groups"]["clean"]["nothing"]
    assert res["empty_second"] == ["c12", "c14", "c15"] and res["sizes"]["clean"] == NEED and res["groups"]["more_clean"]["nothing"] == ["c30"]
    answers["second"][p.question(items[1], 0)] = {"reply": {"findings": []}}
    assert summary(items, answers, frames, marks, [])["passed"] is False
    assert summary(items[:-3], answers, frames, marks, [])["passed"] is None, "fewer than 20 clean clips"
    with mock.patch.dict(os.environ), mock.patch.object(sys.modules[__name__], "run", lambda _a: "run"):
        os.environ.pop(q.GUARDED, None)
        assert gpu(None) == "run"

    guard = s.clip_end_module()  # the time is kept by the guard: a child that hangs is stopped
    with tempfile.TemporaryDirectory() as tmp, mock.patch.object(guard, "gpu", lambda: (0, 0)), contextlib.redirect_stdout(io.StringIO()):
        script = Path(tmp) / "hangs.py"
        script.write_text("import time\ntime.sleep(60)\n", encoding="utf-8")
        t = time.time()
        with contextlib.suppress(SystemExit):
            guard.guard(Path(tmp), script=str(script), sheet_sums=str, max_sec=1)
        assert time.time() - t < 20 and "over" in s.read_journal(Path(tmp) / "runs.jsonl")[0]["stopped"]
    print("selftest: ok")


if __name__ == "__main__":
    s.low_priority()
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["selftest", "rehearse", "dry", "run", "gpu", "asr", "count"])
    a = ap.parse_args()
    globals()[a.cmd](a)
