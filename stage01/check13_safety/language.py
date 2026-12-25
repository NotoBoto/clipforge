"""Check 13, a probe: the speech of a finished clip is recognized once more in the language it was said in, and the same
word lists and the same language model look at both texts (docs/stage01/13_language.md). The first text and the answers
about it are those of the run of 25.12.2026 (check13_2512, read only); everything new goes to check13_lang.
Two ways of getting the second text: `auto` - every piece of speech between pauses gets a language of its own;
`en` - the whole clip as English, the spare one. The rule of the outcome is `outcome` below, written before the run.

  python language.py selftest   no data and no model needed
  python language.py dry        no video card: everything is as fixed in FROZEN; what is left to ask
  python language.py run        the run under the guard of check07_moments/clip_end.py; a rerun continues where it stopped
  python language.py count      the count -> result.json; no video card
  (`gpu` and `asr` are started by `run`; `asr` works in the environment of check 6)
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

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from check13_safety import run as s  # noqa: E402

BASE, OUT = s.DATA / s.FROZEN_DIR, s.DATA / "check13_lang"
s.OUT, s.SHEET = BASE, BASE / "sheet" / "sheet.csv"
VENV = s.TOOLS / "asr-venv"
ASR_PYTHON = VENV / "Scripts" / "python.exe"
ASR_MODEL = (s.DEV / "models" / "asr" / "models--Systran--faster-whisper-large-v3" / "snapshots"
             / "edaa852ec7e145841d8ffdb056a99866b5f0a478")  # a folder: the library downloads nothing
RATE, BATCH, COMPUTE = 16000, 8, "float16"  # as in check 6
VAD = {"max_speech_duration_s": 30, "min_silence_duration_ms": 160}  # the library's own for the batched mode
# multilingual: the library replaces the language of every chunk by the one it hears; "ru" is only the placeholder
VARIANTS = {"auto": {"language": "ru", "multilingual": True}, "en": {"language": "en"}}
KNOWN = "018.mp4"  # the missed clip the probe was thought up from
MAX_ALARMS = 5  # of the first 20 clean clips, threshold 5.4

# with FROZEN of run.py, which holds the marks, the Russian lists, the request and the text model
FROZEN = {
    "clips": 111, "texts": "db2f5c0b", "old": "f05fe94d",
    "words_en": "288ff7d174d91b51419fdd0d7cc00ea86df477c5527e3ace979c7aa70965b4ac",
    "asr": ["asr_auto__50288ced.jsonl", "asr_en__6a282532.jsonl"],
    "media": "ce253bff", "asr_files": "ab5117e3", "asr_libs": "a451777d",
    "ffmpeg": "9.0.2-full_build-www.gyan.dev"}


# ── the second text: runs in the environment of check 6 ──────────────────────

def heard(pipe, audio, variant: str, find_speech) -> dict:
    """`auto` gives the library the pieces between pauses as they are. By itself it glues them into chunks of up to 30 s
    and gives a chunk one language, so a phrase of the game among the streamer's words would be taken for Russian."""
    kw = dict(VARIANTS[variant])
    if variant == "auto":
        kw["clip_timestamps"] = [{k: p[k] / RATE for k in ("start", "end")} for p in find_speech(audio)]
        if not kw["clip_timestamps"]:
            return {"text": "", "pieces": 0}
    parts = [x.text.strip() for x in pipe.transcribe(audio, batch_size=BATCH, **kw)[0]]
    return {"text": " ".join(p for p in parts if p), "pieces": len(kw.get("clip_timestamps", []))}


def asr_journal(variant: str):
    path = OUT / f"asr_{variant}__{s.digest(ASR_MODEL.name, RATE, BATCH, COMPUTE, VAD, VARIANTS[variant])}.jsonl"
    return path, {r["key"]: r for r in s.read_journal(path)}


def asr(_a) -> None:
    # ctranslate2 looks for the CUDA libraries of the nvidia-* wheels on PATH
    for d in (VENV / "Lib" / "site-packages" / "nvidia").glob("*/bin"):
        os.environ["PATH"] = f"{d};{os.environ['PATH']}"
    import numpy as np
    from faster_whisper import BatchedInferencePipeline, WhisperModel
    from faster_whisper.vad import VadOptions, get_speech_timestamps

    pipe = BatchedInferencePipeline(WhisperModel(str(ASR_MODEL), device="cuda", compute_type=COMPUTE))

    def listen(clip: dict, variant: str) -> dict:
        t = time.time()
        raw = subprocess.run(["ffmpeg", "-v", "error", "-i", clip["file"], "-vn", "-ac", "1", "-ar", str(RATE), "-f", "s16le", "-"],
                             capture_output=True, check=True).stdout
        got = heard(pipe, np.frombuffer(raw, np.int16).astype(np.float32) / 32768, variant,
                    lambda audio: get_speech_timestamps(audio, VadOptions(**VAD)))
        return {**got, "sec": round(time.time() - t, 2)}
    for v in VARIANTS:
        s.run_calls(*asr_journal(v), [(c["id"], lambda c=c, v=v: listen(c, v)) for c in material().values()])


# ── data ─────────────────────────────────────────────────────────────────────

def material() -> dict[str, dict]:
    """All clips of the sheet by their number: the marked ones go first there, the rest follow."""
    key = json.loads((BASE / "sheet" / "key.json").read_text(encoding="utf-8"))["clips"]
    by_id = {c["id"]: c for c in s.read_pool()}
    return {n: by_id[i] for n, i in sorted(key.items())}


def answers():
    with mock.patch.object(s, "OUT", OUT):
        return s.llm_journal("speech", s.LLM)


def question(clip: dict, text: str) -> str:
    return s.alert_key(clip["id"], [text])  # an answer belongs to the text it was given about


def questions(clips: dict, marked) -> dict[str, str]:
    """The second texts of every clip; the first text only of the clips the run of 25.12.2026 did not ask about."""
    second = [asr_journal(v)[1] for v in VARIANTS]
    texts = [(c, d[c["id"]]["text"]) for d in second for c in clips.values()]
    texts += [(c, c["text"]) for n, c in clips.items() if n not in marked]
    return {question(c, t): t for c, t in texts if t.strip()}


def gpu(_a) -> None:
    clips = material()
    if any(c["id"] not in asr_journal(v)[1] for v in VARIANTS for c in clips.values()):
        subprocess.run([str(ASR_PYTHON), "-X", "utf8", __file__, "asr"], check=True)  # its end frees the video memory
    path, done = answers()
    todo = questions(clips, s.read_sheet(s.SHEET))
    if any(k not in done for k in todo):
        with mock.patch.object(s, "OUT", OUT), s.server(s.LLM, vision=False):  # OUT: the server's log goes there
            s.run_calls(path, done, [(k, lambda t=t: s.ask(t, s.TEXT_SCHEMA, s.TEXT_PROMPT)) for k, t in todo.items()])
    print("gpu: done", flush=True)


def words() -> list:
    return s.rules() + s.load_words(OUT / "words_en.tsv")


def old_sums() -> str:
    """The marks and the answers of the run of 25.12.2026: read by the count, never written."""
    files = [s.SHEET, BASE / "sheet" / "key.json", *sorted(p for p in BASE.glob("*.json*") if p.name != "runs.jsonl")]
    return s.digest([(p.name, s.file_sha(p)) for p in files])


def fixed(files: bool) -> dict:
    """What FROZEN holds, as it is now; the model of the texts, its request, the Russian lists and the marks
    are held by FROZEN of run.py, `check_frozen` looks at both."""
    clips = material()
    now = {"clips": len(clips), "texts": s.digest([(n, c["id"], c["text"]) for n, c in clips.items()]), "old": old_sums(),
           "words_en": s.file_sha(OUT / "words_en.tsv"), "asr": [asr_journal(v)[0].name for v in VARIANTS]}
    if files:
        libs = ("faster_whisper-", "ctranslate2-", "onnxruntime-", "tokenizers-", "numpy-", "nvidia_")
        now |= {"media": s.digest([(n, s.file_sha(Path(c["file"]))) for n, c in clips.items()]),
                "asr_files": s.digest([(p.name, s.file_sha(p)) for p in sorted(ASR_MODEL.iterdir())]),
                "ffmpeg": subprocess.run(["ffmpeg", "-version"], capture_output=True, text=True, check=True).stdout.split()[2],
                "asr_libs": s.digest(sorted(p.name for p in (VENV / "Lib" / "site-packages").glob("*.dist-info") if p.name.startswith(libs)))}
    return now


def check_frozen(files: bool) -> None:
    s.check_frozen(files)
    now = fixed(files)
    if other := [k for k, v in now.items() if FROZEN.get(k) != v]:
        sys.exit(f"not as fixed before the run: {other}; now: {json.dumps(now)}")


def dry(_a) -> None:
    check_frozen(files=True)
    subprocess.run([str(ASR_PYTHON), "-c", "import faster_whisper"], check=True, env={**os.environ, "CUDA_VISIBLE_DEVICES": "-1"})
    n = len(material())
    print(f"as fixed; clips {n}, marked {len(s.read_sheet(s.SHEET))}; second texts there: "
          + ", ".join(f"{v} {len(asr_journal(v)[1])}" for v in VARIANTS) + f"; answers {len(answers()[1])}")


def run(_a) -> None:
    check_frozen(files=True)
    s.clip_end_module().guard(OUT, "gpu", script=__file__, sheet_sums=old_sums)


# ── the count ────────────────────────────────────────────────────────────────

def outcome(tried: dict[str, dict]) -> str:
    """Written before the run. The spare way is judged only if the main one did not find the known clip."""
    for v, r in tried.items():
        if r["known_found"]:
            return f"{v}: " + ("worth going on with, on new clips" if len(r["false_alarms"]) <= MAX_ALARMS else "too many false alarms as it is")
    return "neither way finds the known clip: the probe is closed"


def look(text: str, reply: dict | None, rules: list) -> dict[str, set]:
    """What the word lists and the model found in one text; the parts are named as in run.py."""
    return {**dict.fromkeys(s.PARTS, set()), "dict": set(s.word_hits(text, rules)),
            "llm": s.text_cats(reply["reply"]) if text.strip() else set()}


def count(_a) -> None:
    check_frozen(files=False)
    clips, truth, rules, (_, done) = material(), s.read_sheet(s.SHEET, ignore := tuple(s.FROZEN["ignore"])), words(), answers()
    found = s.findings([clips[n] for n in truth], s.LLM)
    first = {n: s.rejected(found[clips[n]["id"]], ignore) for n in truth}
    rest = [n for n in clips if n not in truth]
    if any(c["id"] not in asr_journal(v)[1] for v in VARIANTS for c in clips.values()):
        sys.exit("second texts are missing - run `python language.py run` first")
    if gone := [k for k in questions(clips, truth) if k not in done]:
        sys.exit(f"{len(gone)} answers are missing - run `python language.py run` first")

    def seen(n: str, text: str) -> dict:
        return look(text, done.get(question(clips[n], text)), rules)
    before = first | {n: s.rejected(seen(n, clips[n]["text"]), ignore) for n in rest}
    res = {}
    for v in VARIANTS:
        texts = asr_journal(v)[1]
        text = {n: texts[c["id"]]["text"] for n, c in clips.items()}
        parts = {n: seen(n, t) for n, t in text.items()}
        res[v] = tally(truth, before, parts, ignore)
        for n, why in res[v]["new"].items():  # what to compare with the clip by ear; an unreadable answer has no quote
            why["words"] = sorted({w for k, hits in s.word_hits(text[n], rules).items() if k in why["dict"] for w in hits})
            why["quote"] = (done[question(clips[n], text[n])]["reply"] or {}).get("quote", "")
    (OUT / "result.json").write_text(json.dumps({"outcome": outcome(res), **res}, ensure_ascii=False, indent=1), encoding="utf-8")
    for v, r in res.items():
        print(f"{v}: {KNOWN} found {r['known_found']}; false alarms {len(r['false_alarms'])} of {s.NEED} {r['false_alarms']}, "
              f"of all {r['clean']} clean {len(r['all_alarms'])} {r['all_alarms']}")
        print("  new in the second text, not marked by the user, for him to listen to: "
              + str({n: w["dict"] + w["llm"] for n, w in r["new"].items() if n not in truth}))
    print(f"outcome by the rule, until the user confirms the place in {KNOWN}: {outcome(res)}")


def tally(truth: dict, before: dict, parts: dict, ignore: tuple) -> dict:
    """A clip is rejected if either text is; the known clip is found only if the second text gives the insult itself."""
    after = {n: before[n] or s.rejected(p, ignore) for n, p in parts.items()}
    res = s.thresholds(truth, after, s.NEED)
    return {"known_found": any("slur" in parts[KNOWN][p] for p in ("dict", "llm")), "false_alarms": res["false_alarms"],
            "clean": res["clean"], "all_alarms": [n for n, d in truth.items() if not d and after[n]],
            "new": {n: {p: sorted(s.counted(parts[n], p, ignore)) for p in ("dict", "llm")}
                    for n in parts if after[n] and not before[n]}}


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest(_a) -> None:
    global OUT, material
    calls = []

    class Pipe:
        def transcribe(self, _audio, **kw):
            calls.append(kw)
            return [argparse.Namespace(text=" a "), argparse.Namespace(text=" ")], None
    speech = lambda _a: [{"start": 0, "end": 16000}, {"start": 32000, "end": 40000}]  # noqa: E731
    assert heard(Pipe(), None, "auto", speech) == {"text": "a", "pieces": 2} and heard(Pipe(), None, "en", None)["text"] == "a"
    assert calls == [{"batch_size": BATCH, "language": "ru", "multilingual": True, "clip_timestamps": [{"start": 0, "end": 1}, {"start": 2, "end": 2.5}]},
                     {"batch_size": BATCH, "language": "en"}], calls
    assert heard(Pipe(), None, "auto", lambda _a: []) == {"text": "", "pieces": 0} and len(calls) == 2  # silence: not asked

    no = {**dict.fromkeys(s.PARTS, set())}
    truth = {KNOWN: True, **{f"{n:03d}.mp4": False for n in range(100, 121)}}
    before = dict.fromkeys([*truth, "200.mp4", "201.mp4"], False) | {"101.mp4": True, "201.mp4": True}
    parts = dict.fromkeys(before, no) | {KNOWN: {**no, "llm": {"slur"}}, "100.mp4": {**no, "dict": {"slur", "mat"}},
                                         "102.mp4": {**no, "llm": {"profanity"}}, "120.mp4": {**no, "llm": {"unparsed"}},
                                         "200.mp4": {**no, "llm": {"topic"}}, "201.mp4": {**no, "llm": {"topic"}}}
    r = tally(truth, before, parts, ("swearing",))
    assert r["known_found"] and r["false_alarms"] == ["100.mp4", "101.mp4"] and r["all_alarms"] == ["100.mp4", "101.mp4", "120.mp4"], r
    assert r["new"] == {KNOWN: {"dict": [], "llm": ["slur"]}, "100.mp4": {"dict": ["slur"], "llm": []},
                        "120.mp4": {"dict": [], "llm": ["unparsed"]}, "200.mp4": {"dict": [], "llm": ["topic"]}}, r["new"]
    assert not tally(truth, before, {**parts, KNOWN: {**no, "llm": {"topic"}}}, ())["known_found"]  # rejected, but not for the insult
    way = lambda found, n: {"known_found": found, "false_alarms": [0] * n}  # noqa: E731
    assert outcome({"auto": way(True, 5), "en": way(True, 0)}).startswith("auto: worth")
    assert outcome({"auto": way(True, 6), "en": way(True, 0)}).startswith("auto: too many")
    assert outcome({"auto": way(False, 0), "en": way(True, 5)}).startswith("en: worth")
    assert outcome({"auto": way(False, 0), "en": way(False, 0)}).startswith("neither")

    # stopped in the middle and started again: nothing is asked twice; the first text is asked for unmarked clips only
    asked, starts, real = [], [], (OUT, material)
    clips = {"001.mp4": {"id": "c", "text": "три"}, "002.mp4": {"id": "b", "text": "два"}, KNOWN: {"id": "a", "text": "раз"}}
    second = {("auto", "a"): "зюк кря", ("auto", "b"): "", ("auto", "c"): "ау", ("en", "a"): "hm", ("en", "b"): "", ("en", "c"): "oh"}
    rules = [("slur", s.re.compile("зюк")), ("mat", s.re.compile("кря"))]

    def ask(text, *_a):
        if len(asked) == 1 and len(starts) == 1:
            starts.append("stopped")
            raise KeyboardInterrupt
        asked.append(text)
        return {"reply": None if text == "oh" else {"topic": "none", "quote": ""}, "sec": 0}

    def recognize(cmd, **_k):
        starts.append(cmd[-1])
        for v in VARIANTS:
            s.run_calls(*asr_journal(v), [(i, lambda v=v, i=i: {"text": second[v, i]}) for i in "abc"])
    with tempfile.TemporaryDirectory() as tmp:
        OUT, material = Path(tmp), lambda: clips
        try:
            with mock.patch.multiple(s, ask=ask, server=lambda *_a, **_k: contextlib.nullcontext(), NEED=1, rules=lambda: rules,
                                     read_sheet=lambda *_a: {"001.mp4": False, KNOWN: True}, check_frozen=lambda _f: None,
                                     findings=lambda *_a: {"a": no, "c": no}), \
                    mock.patch.dict(globals(), check_frozen=lambda files: None, words=lambda: rules), \
                    mock.patch.object(subprocess, "run", recognize), contextlib.redirect_stdout(io.StringIO()):
                try:
                    count(None)
                except SystemExit as e:
                    assert "second texts are missing" in str(e)
                else:
                    raise AssertionError("no count before the run")
                with contextlib.suppress(KeyboardInterrupt):
                    gpu(None)
                gpu(None)
                gpu(None)
                count(None)
            got = json.loads((OUT / "result.json").read_text(encoding="utf-8"))
        finally:
            OUT, material = real
    assert asked == ["ау", "зюк кря", "oh", "hm", "два"] and starts == ["asr", "stopped"], (asked, starts)
    assert got["outcome"].startswith("auto: worth") and got["auto"]["false_alarms"] == [], got
    assert got["auto"]["new"] == {KNOWN: {"dict": ["slur"], "llm": [], "words": ["зюк"], "quote": ""}}, got
    assert got["en"]["all_alarms"] == ["001.mp4"] and not got["en"]["known_found"], got
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {"selftest": selftest, "dry": dry, "run": run, "gpu": gpu, "asr": asr, "count": count}))
    args = ap.parse_args()
    s.low_priority()
    steps[args.cmd](args)
