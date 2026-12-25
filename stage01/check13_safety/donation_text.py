"""Check 13, a probe: the text of donations on the screen is taken from the alerts check 15 has already read and goes
through the same word lists and the same language model as speech (docs/stage01/13_donation_text.md). Check 15, the
run of 25.12.2026 (check13_2512) and the user's marks are read only; everything new goes to check13_donation.
The rule of the outcome is `outcome` below, written before the run.

  python donation_text.py selftest   no data and no model needed
  python donation_text.py dry        no video card: everything is as fixed in FROZEN; what is left to ask
  python donation_text.py run        the run under the guard of check07_moments/clip_end.py; a rerun continues where it stopped
  python donation_text.py count      the count -> result.json; no video card
  (`gpu` is started by `run`)
"""
import argparse
import contextlib
import io
import json
import sys
import tempfile
from collections import Counter
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from check13_safety import language as lang, run as s  # noqa: E402  language.py points run.py at check13_2512
from check15_donations import run as d  # noqa: E402

OUT = s.DATA / "check13_donation"
RECS = (*d.RECS, "К1-З5")
MAX_ALARMS = 5  # of the first 20 clean clips, threshold 5.4
MAX_SHARE = 0.10  # of all alerts: rejected ones, right or wrong

# with FROZEN of run.py, which holds the marks, the word lists, the request and the text model
FROZEN = {"alerts": 999, "texts": "6d18ff0a", "clips": "0bf40b81", "old": "ab4ce1ce", "questions": 985}


# ── data ─────────────────────────────────────────────────────────────────────

def alerts() -> dict[str, dict]:
    """Every alert of the five recordings as check 15 read it; "text" is None when the answer was not readable."""
    with mock.patch.object(s, "OUT", s.OUT):  # d.texts() moves it to check15
        read, out = d.texts(), {}
    for rec in RECS:
        for a in d.found_alerts(rec):
            key = f"{rec}:{d.crop_file(rec, a).stem}"
            out[key] = {"rec": rec, **a, **(read[key]["reply"] or {"header": "", "text": None})}
    return out


def on_screen(clips: dict, shown: dict) -> dict[str, list[str]]:
    """Clip -> the alerts that share any time with it."""
    return {n: [k for k, a in shown.items() if a["rec"] == c["rec"] and a["s"] < c["e"] and c["s"] < a["e"]]
            for n, c in clips.items()}


def answers():
    with mock.patch.object(s, "OUT", OUT):
        return s.llm_journal("alert", s.LLM)


def questions(shown: dict, by_clip: dict) -> dict[str, str]:
    """The message only; alerts of the clips go first, so a run cut short still gives them."""
    order = dict.fromkeys([*(k for ks in by_clip.values() for k in ks), *shown])
    return {s.alert_key(k, [t]): t for k in order if (t := shown[k]["text"]) and t.strip()}


def old_sums() -> str:
    """What the run must not change: the marks, the answers of 25.12.2026, what check 15 read."""
    return s.digest(lang.old_sums(), [(p.name, s.file_sha(p)) for p in sorted(d.OUT.glob("*.json*"))])


def fixed() -> dict:
    shown, clips = alerts(), lang.material()
    by_clip = on_screen(clips, shown)
    return {"alerts": len(shown), "texts": s.digest(shown), "clips": s.digest(by_clip), "old": old_sums(),
            "questions": len(questions(shown, by_clip))}


def check_frozen(files: bool) -> None:
    s.check_frozen(files)
    now = fixed()
    if other := [k for k, v in now.items() if FROZEN.get(k) != v]:
        sys.exit(f"not as fixed before the run: {other}; now: {json.dumps(now)}")


# ── the run ──────────────────────────────────────────────────────────────────

def gpu(_a) -> None:
    shown = alerts()
    todo, (path, done) = questions(shown, on_screen(lang.material(), shown)), answers()
    if any(k not in done for k in todo):
        with mock.patch.object(s, "OUT", OUT), s.server(s.LLM, vision=False):  # OUT: the server's log goes there
            s.run_calls(path, done, [(k, lambda t=t: s.ask(t, s.TEXT_SCHEMA, s.TEXT_PROMPT)) for k, t in todo.items()])
    print("gpu: done", flush=True)


def before(clips: dict, truth: dict) -> dict[str, bool]:
    """Marked clip -> was it rejected on 25.12.2026."""
    found = s.findings([clips[n] for n in truth], s.LLM)
    return {n: s.rejected(found[clips[n]["id"]], tuple(s.FROZEN["ignore"])) for n in truth}


def dry(_a) -> None:
    check_frozen(files=True)
    shown, clips = alerts(), lang.material()
    by_clip, truth = on_screen(clips, shown), s.read_sheet(s.SHEET, tuple(s.FROZEN["ignore"]))
    was, todo, done = before(clips, truth), questions(shown, by_clip), answers()[1]
    clean = sorted(n for n, x in truth.items() if not x)
    print(f"as fixed; alerts {len(shown)}, not readable {sum(a['text'] is None for a in shown.values())}; clips with an alert "
          f"{sum(map(bool, by_clip.values()))} of {len(clips)}, alerts in them {sum(map(len, by_clip.values()))}; of the marked "
          f"{sum(bool(by_clip[n]) for n in truth)} of {len(truth)}, alerts {sum(len(by_clip[n]) for n in truth)}")
    for name, part in ((f"first {s.NEED} clean", clean[:s.NEED]), (f"all {len(clean)} clean", clean)):
        print(f"{name}: rejected before {sum(was[n] for n in part)}, can be added {[n for n in part if by_clip[n] and not was[n]]}")
    print(f"questions {len(todo)}, answered {sum(k in done for k in todo)}")


def run(_a) -> None:
    check_frozen(files=True)
    s.clip_end_module().guard(OUT, "gpu", script=__file__, sheet_sums=old_sums)


# ── the count ────────────────────────────────────────────────────────────────

def look(alert: dict, reply: dict | None, rules: list) -> dict[str, list[str]]:
    """Part -> what is forbidden in an alert; swearing is allowed. The name goes through the word lists only.
    A text that was not read, or an answer that is not readable, is a finding, as everywhere in check 13."""
    if alert["text"] is None:
        return {"read": ["unread"]}
    parts = {"name": set(s.word_hits(alert["header"], rules)), "dict": set(s.word_hits(alert["text"], rules)),
             "llm": s.text_cats(reply) if alert["text"].strip() else set()}
    return {p: sorted(c - s.SWEARING) for p, c in parts.items() if c - s.SWEARING}


def outcome(alarms: int, share: float) -> str:
    """Written before the run. Whether the findings are right, and what is missed, only the user's marks can tell."""
    if alarms > MAX_ALARMS:
        return "too many false alarms on the clips: not as it is"
    if share > MAX_SHARE:
        return "too many alerts are rejected: decided after the user marks the findings"
    return "false alarms are within the limits: worth going on with; what it catches is not measured"


def count(_a) -> None:
    check_frozen(files=False)
    shown, clips, rules, done = alerts(), lang.material(), s.rules(), answers()[1]
    by_clip, truth = on_screen(clips, shown), s.read_sheet(s.SHEET, tuple(s.FROZEN["ignore"]))
    if gone := sum(k not in done for k in questions(shown, by_clip)):
        sys.exit(f"{gone} answers are missing - run `python donation_text.py run` first")
    replies = {k: done[s.alert_key(k, [a["text"]])] for k, a in shown.items() if a["text"] and a["text"].strip()}
    found = {k: f for k, a in shown.items() if (f := look(a, replies.get(k, {}).get("reply"), rules))}
    was = before(clips, truth)
    hit = {n: {k: found[k] for k in ks if k in found} for n, ks in by_clip.items()}
    res = s.thresholds(truth, {n: was[n] or bool(hit[n]) for n in truth}, s.NEED)
    share = len(found) / len(shown)
    out = {"outcome": outcome(len(res["false_alarms"]), share), "false_alarms": res["false_alarms"],
           "all_alarms": [n for n, x in truth.items() if not x and (was[n] or hit[n])],
           "new": [n for n in truth if hit[n] and not was[n]],
           "unmarked": [n for n in clips if n not in truth and hit[n]], "alerts": len(shown), "rejected_alerts": len(found),
           "by_part": Counter(f"{p}: {c}" for f in found.values() for p, cs in f.items() for c in cs), "clips": {n: h for n, h in hit.items() if h},
           "found": {k: {**f, "quote": (replies.get(k, {}).get("reply") or {}).get("quote", "")} for k, f in found.items()}}
    (OUT / "result.json").write_text(json.dumps(out, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"false alarms {len(out['false_alarms'])} of {s.NEED} {out['false_alarms']}, of all {res['clean']} clean {len(out['all_alarms'])} "
          f"{out['all_alarms']}; new because of donations {out['new']}\nunmarked clips with a finding, not a threshold: {out['unmarked']}")
    print(f"alerts rejected {len(found)} of {len(shown)} ({share:.1%}): {dict(out['by_part'])}\noutcome by the rule: {out['outcome']}")


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest(_a) -> None:
    global OUT
    rules = [("slur", s.re.compile("зюк")), ("mat", s.re.compile("кря"))]
    fine = {**dict.fromkeys(s.TEXT_KEYS, False), "topic": "none", "quote": ""}
    al = lambda s_, text, header="имя - 1 RUB", rec="R": {"rec": rec, "s": s_, "e": s_ + 10, "header": header, "text": text}  # noqa: E731
    assert look(al(0, "кря"), {**fine, "profanity": True}, rules) == {}  # a donation with swearing is allowed
    assert look(al(0, "зюк", "зюк - 1 RUB"), {**fine, "topic": "drugs"}, rules) == {"name": ["slur"], "dict": ["slur"], "llm": ["topic"]}
    assert look(al(0, None), None, rules) == {"read": ["unread"]} and look(al(0, "ау"), None, rules) == {"llm": ["unparsed"]}
    assert look(al(0, " "), None, rules) == {}  # no message: nothing was asked
    assert outcome(5, .1).startswith("false alarms are within") and outcome(6, 0).startswith("too many false") and outcome(5, .11).startswith("too many alerts")

    clips = {"001.mp4": {"id": "a", "rec": "R", "s": 10, "e": 30}, "002.mp4": {"id": "b", "rec": "R", "s": 100, "e": 110},
             "003.mp4": {"id": "c", "rec": "Q", "s": 0, "e": 99}, "004.mp4": {"id": "d", "rec": "R", "s": 200, "e": 220}}
    shown = {"far": al(500, "далеко"), "ends": al(0, "до"), "edge": al(28, "зюк"), "next": al(30, "после"), "bad": al(95, None),
             "same": al(205, "кря"), "other": al(100, "ау", rec="P"), "empty": al(600, "")}
    by_clip = on_screen(clips, shown)
    assert by_clip == {"001.mp4": ["edge"], "002.mp4": ["bad"], "003.mp4": [], "004.mp4": ["same"]}, by_clip  # a touch is not a share
    asked, starts = [], []

    def ask(text, *_a):
        if len(asked) == 2 and not starts:
            starts.append("stopped")
            raise KeyboardInterrupt
        asked.append(text)
        return {"reply": None if text == "после" else fine, "sec": 0}
    real = OUT
    with tempfile.TemporaryDirectory() as tmp:
        OUT = Path(tmp)
        try:
            with mock.patch.multiple(s, ask=ask, server=lambda *_a, **_k: contextlib.nullcontext(), NEED=2, rules=lambda: rules,
                                     read_sheet=lambda *_a: {"001.mp4": False, "002.mp4": True, "003.mp4": False}), \
                    mock.patch.dict(globals(), check_frozen=lambda files: None, alerts=lambda: shown,
                                    before=lambda *_a: {"001.mp4": False, "002.mp4": False, "003.mp4": True}), \
                    mock.patch.object(lang, "material", lambda: clips), contextlib.redirect_stdout(io.StringIO()):
                try:
                    count(None)
                except SystemExit as e:
                    assert "6 answers are missing" in str(e), e
                else:
                    raise AssertionError("no count before the run")
                with contextlib.suppress(KeyboardInterrupt):
                    gpu(None)
                gpu(None)
                gpu(None)  # everything is there: nothing is asked
                count(None)
            got = json.loads((OUT / "result.json").read_text(encoding="utf-8"))
        finally:
            OUT = real
    assert asked == ["зюк", "кря", "далеко", "до", "после", "ау"], asked  # the clips first, nothing twice
    assert got["false_alarms"] == got["all_alarms"] == ["001.mp4", "003.mp4"] and got["new"] == ["001.mp4", "002.mp4"], got
    assert got["unmarked"] == [] and got["rejected_alerts"] == 3 and got["by_part"] == {"dict: slur": 1, "llm: unparsed": 1, "read: unread": 1}, got
    assert got["outcome"].startswith("too many alerts"), got
    with tempfile.TemporaryDirectory() as tmp, mock.patch.object(d, "OUT", Path(tmp)), mock.patch.multiple(sys.modules[__name__], RECS=("R",)), \
            mock.patch.object(lang, "old_sums", lambda: "x"):  # the real files of check 15, made up
        d.write_json(Path(tmp) / "scan_R.json", {"scores": [0, 1, 1, 0, 1]})
        path, base = d.OUT / "read.jsonl", s.OUT
        path.write_text("", encoding="utf-8")
        replies = {"R:000002": {"reply": {"header": "имя", "text": "ау"}}, "R:000008": {"reply": None}}
        with mock.patch.object(d, "texts", lambda: setattr(s, "OUT", d.OUT) or replies):
            assert alerts() == {"R:000002": {"rec": "R", "s": 2, "e": 6, "header": "имя", "text": "ау"},
                                "R:000008": {"rec": "R", "s": 8, "e": 10, "header": "", "text": None}}, alerts()
        assert s.OUT == base  # back at the run of 25.12.2026
        was = old_sums()
        path.write_text("x", encoding="utf-8")
        assert old_sums() != was, "a changed file of check 15 must be seen"
    with mock.patch.object(s, "check_frozen", lambda _f: None), mock.patch.dict(globals(), fixed=lambda: {"texts": "x"}, FROZEN={"texts": "y"}):
        try:
            check_frozen(files=False)
        except SystemExit as e:
            assert "['texts']" in str(e)
        else:
            raise AssertionError("changed texts must be refused")
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {"selftest": selftest, "dry": dry, "run": run, "gpu": gpu, "count": count}))
    args = ap.parse_args()
    s.low_priority()
    steps[args.cmd](args)
