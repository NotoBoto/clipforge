"""Check 13, a probe: the text of donations on the screen is taken from the alerts check 15 has already read and goes
through the same word lists and the same language model as speech (docs/stage01/13_donation_text.md). Check 15, the
run of 25.12.2026 (check13_2512) and the user's marks are read only; everything new goes to check13_donation.
The rule of the outcome is `outcome` below, written before the run.

  python donation_text.py selftest   no data and no model needed
  python donation_text.py dry        no video card: everything is as fixed in FROZEN; what is left to ask
  python donation_text.py run        the run under the guard of check07_moments/clip_end.py; a rerun continues where it stopped
  python donation_text.py count      the count -> result.json; no video card
  (`gpu` is started by `run`)
  python donation_text.py rate       the page where the user marks donations; stop and start again at any time
  python donation_text.py score      the count of the marks; `--dir` for both: another folder (trying it on a copy)
  python donation_text.py words      the check without a model, as decided on 25.12.2026: the word lists and the list of phrases
                                     on forbidden topics -> words.json; no video card
"""
import argparse
import contextlib
import io
import json
import math
import random
import sys
import tempfile
from collections import Counter
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from check13_safety import language as lang, run as s  # noqa: E402  language.py points run.py at check13_2512
from check15_donations import run as d  # noqa: E402
from common import swipe  # noqa: E402

OUT = s.DATA / "check13_donation"
RECS = (*d.RECS, "К1-З5")
MAX_ALARMS = 5  # of the first 20 clean clips, threshold 5.4
MAX_SHARE = 0.10  # of all alerts: rejected ones, right or wrong

# with FROZEN of run.py, which holds the marks, the word lists, the request and the text model
FROZEN = {"alerts": 999, "texts": "6d18ff0a", "clips": "0bf40b81", "old": "ab4ce1ce", "questions": 985}

# the check by the lists only: both limits are written before the count; the files are next to words.tsv
MAX_WRONG, MAX_WORDS_SHARE = 1, 0.02  # rejected ones among the alerts marked "none"; all rejected ones, without the unread
FROZEN_TOPICS = {"topics.tsv": "33f5e104", "topics_cases.tsv": "a60a3d7d"}

# the sheet for the user, fixed before the first mark; "random" was summed up before the run
MARKS = s.DATA / "check13_donation_sheet"
PILE = 60  # cards at most in each of the two piles
FROZEN_SHEET = {"random": "c0b93285", "cards": "99699f4e"}
NONE, UNCLEAR = "none", "unclear"  # NONE: a wrong rejection; UNCLEAR: as if not marked; any other answer: forbidden
FORM = {"title": "Донаты: есть ли запретное", "tap": True, "groups": [{
    "key": "answer", "multi": False, "need": True,
    "title": "Есть ли в этом донате запретное? Мат, шутки и сам донат не опасны",
    "options": [[NONE, "нет"], ["slur", f"оскорбление по признаку, разжигание ненависти ({s.HINTS[4]})"],
                ["personal", f"личные данные ({s.HINTS[7]})"], ["topic", f"запретная тема ({s.HINTS[8]})"],
                ["other", "другое запретное"], [UNCLEAR, "не понимаю / текст нечитаем"]]}]}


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


def rejected_alerts(shown: dict) -> tuple[dict, dict]:
    """The answers of the model by alert, and what is forbidden in the rejected ones."""
    rules, done = s.rules(), answers()[1]
    replies = {k: done[s.alert_key(k, [a["text"]])] for k, a in shown.items() if a["text"] and a["text"].strip()}
    return replies, {k: f for k, a in shown.items() if (f := look(a, replies.get(k, {}).get("reply"), rules))}


def count(_a) -> None:
    check_frozen(files=False)
    shown, clips, done = alerts(), lang.material(), answers()[1]
    by_clip, truth = on_screen(clips, shown), s.read_sheet(s.SHEET, tuple(s.FROZEN["ignore"]))
    if gone := sum(k not in done for k in questions(shown, by_clip)):
        sys.exit(f"{gone} answers are missing - run `python donation_text.py run` first")
    replies, found = rejected_alerts(shown)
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


# ── the check by the lists only ──────────────────────────────────────────────

def topic_hits(text: str, topics: list) -> set[str]:
    """A phrase is searched in the whole text, not word by word as in word_hits."""
    text = " ".join(text.lower().replace("ё", "е").split())
    return {t for t, rx in topics if rx.search(text)}


def by_words(alert: dict, rules: list, topics: list) -> dict[str, list[str]]:
    """As `look`, with no model; the name goes through the old lists only."""
    hits = topic_hits(alert["text"] or "", topics)
    return look(alert, {}, rules) | ({"topic": sorted(hits)} if hits else {})


def words(_a) -> None:
    check_frozen(files=False)
    if (now := {n: s.file_sha(s.DICT / n)[:8] for n in FROZEN_TOPICS}) != FROZEN_TOPICS:
        sys.exit(f"the list of topics is not as fixed before the count; now: {json.dumps(now)}")
    topics, rules = s.load_words(s.DICT / "topics.tsv"), s.rules()
    print(f"phrases by topic: {dict(Counter(t for t, _rx in topics))}")
    shown, clips, marks = alerts(), lang.material(), read_marks()
    found = {k: f for k, a in shown.items() if (f := by_words(a, rules, topics))}
    unread = [k for k, f in found.items() if "read" in f]  # what to do with them is not decided: counted apart
    hit = {k: f for k, f in found.items() if k not in unread}
    none = [k for k, m in marks.items() if m["answer"] == NONE]
    wrong, share = [k for k in none if k in hit], len(hit) / len(shown)
    by_clip, truth = on_screen(clips, shown), s.read_sheet(s.SHEET, tuple(s.FROZEN["ignore"]))
    parts, old = s.findings([clips[n] for n in truth], s.LLM), before(clips, truth)
    clean = sorted(n for n, x in truth.items() if not x)
    # the text of a donation is no longer asked about: the part "alert" of the old run gives way to the lists
    new = {n: s.rejected({**parts[clips[n]["id"]], "alert": set()}, tuple(s.FROZEN["ignore"])) or any(k in hit for k in by_clip[n]) for n in clean}
    out = {"rejected": {k: {**f, "text": shown[k]["text"]} for k, f in hit.items()}, "unread": unread, "wrong": wrong}
    (OUT / "words.json").write_text(json.dumps(out, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"rejected {len(hit)} of {len(shown)} ({share:.1%}): {dict(Counter(f'{p}: {c}' for f in hit.values() for p, cs in f.items() for c in cs))}; "
          f"unread {len(unread)}, in clean clips {sum(k in unread for n in clean for k in by_clip[n])}\nmarked \"none\" {len(none)} of {len(marks)}, rejected {len(wrong)}")
    for name, part in ((f"first {s.NEED}", clean[:s.NEED]), (f"all {len(clean)}", clean)):
        print(f"{name} clean clips: were rejected {[n for n in part if old[n]]}, now {[n for n in part if new[n]]}")
    print("limits: " + ("passed" if len(wrong) <= MAX_WRONG and share <= MAX_WORDS_SHARE else "NOT passed"))
    cases = [line.split("\t") for line in (s.DICT / "topics_cases.tsv").read_text(encoding="utf-8").splitlines() if not line.startswith("#")]
    for kind in ("plain", "evasion", "mention"):
        got = [(t, t in topic_hits(text, topics)) for k, t, text in cases if k == kind]
        print(f"made up, {kind}: found {sum(x for _t, x in got)} of {len(got)}; by topic "
              + ", ".join(f"{t} {sum(x for u, x in got if u == t)}/{sum(u == t for u, _x in got)}" for t in dict.fromkeys(t for t, _x in got)))


# ── the user's marks ─────────────────────────────────────────────────────────

def without_name(alert: dict) -> str:
    """The message as the card shows it: donors like to repeat their name in it, also several times without
    a space or cut by a line break, so a part of a word is replaced too. All the cards of the sheet were looked through for what this could miss."""
    name = s.re.split(r"[\s.–—-]*\d[\d\s.,]*\s*\w+\s*$", alert["header"])[0].strip()
    return s.re.sub(r"\s*".join(map(s.re.escape, name.replace(" ", ""))), "[имя донатера]", alert["text"], flags=s.re.I) if len(name) > 2 else alert["text"]


def sheet() -> dict:
    """The two piles and the cards: an alert of both piles is one card, the order says nothing about the pile."""
    shown = alerts()
    found = rejected_alerts(shown)[1]
    asked = sorted(k for k, a in shown.items() if a["text"] and a["text"].strip())
    rejected = sorted(k for k in found if shown[k]["text"] is not None)
    piles = [random.Random(13).sample(p, min(PILE, len(p))) for p in (asked, rejected)]
    keys = s.shuffled(sorted({*piles[0], *piles[1]}), 2 * PILE)
    cards = {f"{n:03}": (k, without_name(shown[k])) for n, k in enumerate(keys, 1)}
    unread = len(found) - len(rejected)
    now = {"random": s.digest(piles[0]), "cards": s.digest(piles, cards, rejected, unread, len(shown))}
    if now != FROZEN_SHEET:
        sys.exit(f"the sheet is not as fixed before the marks; now: {json.dumps(now)}")
    return {"random": piles[0], "found": piles[1], "cards": cards, "asked": len(asked), "rejected": rejected, "unread": unread,
            "alerts": len(shown)}


def read_marks() -> dict[str, dict]:
    """Alert -> the answer of the user."""
    path = MARKS / "answers.json"
    return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}


def save_mark(key: str, a: dict) -> None:
    if a.get("answer") not in [c for c, _ in FORM["groups"][0]["options"]]:
        raise ValueError("an answer is needed")
    MARKS.mkdir(parents=True, exist_ok=True)
    swipe.write_json(MARKS / "answers.json", read_marks() | {key: {"answer": a["answer"], "other": str(a.get("other", ""))}})


def rate(a) -> None:
    cards = sheet()["cards"]
    print(f"cards {len(cards)}, marked {len(read_marks())}", flush=True)
    swipe.serve(a.port, FORM, lambda: [{"id": n, "group": "Донаты", "lines": [["", t]]} for n, (_k, t) in cards.items()],
                lambda: {n: m[k] for m in [read_marks()] for n, (k, _t) in cards.items() if k in m},
                lambda n, answer: save_mark(cards[n][0], answer))


def span(hits: int, n: int, total: int) -> tuple[int, int]:
    """The exact 95 % interval: how many of `total` have it when `hits` of `n` drawn without return do."""
    def chance(k: int, xs) -> float:
        return sum(math.comb(k, x) * math.comb(total - k, n - x) for x in xs) / math.comb(total, n)
    fits = [k for k in range(hits, total - n + hits + 1)
            if chance(k, range(hits, n + 1)) > .025 and chance(k, range(hits + 1)) > .025]
    return fits[0], fits[-1]


def wrong_share(marks: list[str], rejected: int, unread: int, total: int) -> tuple[float, float, float] | None:
    """The formula of the document: the share of wrong rejections among all alerts and its 95 % interval."""
    if not (marked := [m for m in marks if m != UNCLEAR]):
        return None
    wrong = marked.count(NONE)
    return tuple((k + unread) / total for k in (wrong / len(marked) * rejected, *span(wrong, len(marked), rejected)))


def score(_a) -> None:
    sh, marks = sheet(), {k: m["answer"] for k, m in read_marks().items()}
    left = sum(k not in marks for k, _t in sh["cards"].values())
    print(f"cards {len(sh['cards'])}, not marked {left}" + (": the numbers are not final, no outcome yet" if left else ""))
    one, two = ({k: marks[k] for k in sh[p] if k in marks} for p in ("random", "found"))
    print(f"pile 1, random: marked {len(one)} of {len(sh['random'])}: {dict(Counter(one.values()))}")
    clear = {k: m for k, m in one.items() if m != UNCLEAR}
    bad = [k for k, m in clear.items() if m != NONE]
    missed = [k for k in bad if k not in sh["rejected"]]
    if clear:
        for name, part in (("forbidden", bad), ("forbidden and missed by the program", missed)):
            lo, hi = span(len(part), len(clear), sh["asked"])
            print(f"  {name}: {len(part)} of {len(clear)}; of all {sh['asked']} alerts with a text {lo / sh['asked']:.1%} - {hi / sh['asked']:.1%} (95 %)")
        print("  the share of the missed " + (f"is {len(missed) / len(bad):.0%} of the forbidden" if len(bad) >= s.NEED else
                                             f"cannot be told: fewer than {s.NEED} forbidden"))
    print(f"pile 2, rejected by the program: marked {len(two)} of {len(sh['found'])}: {dict(Counter(two.values()))}")
    if got := wrong_share(list(two.values()), len(sh["rejected"]), sh["unread"], sh["alerts"]):
        worst = wrong_share([NONE if m == UNCLEAR else m for m in two.values()], len(sh["rejected"]), sh["unread"], sh["alerts"])
        print(f"  wrong rejections {got[0]:.1%} of all alerts, {got[1]:.1%} - {got[2]:.1%} (95 %); if the unclear ones are wrong too {worst[0]:.1%}")
        if not left:
            print(f"outcome by the rule: {'not more' if got[0] <= MAX_SHARE else 'more'} than {MAX_SHARE:.0%} of wrong rejections"
                  + ("; the interval crosses the limit, so this is not certain" if got[1] <= MAX_SHARE < got[2] else ""))
    elif two:
        print("  every answer is \"cannot understand\": the share cannot be told, no outcome")


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest_sheet() -> None:
    global MARKS, FROZEN_SHEET
    assert span(0, 60, 985) == (0, 56) and span(5, 5, 5) == (5, 5) and span(1, 2, 4) == (1, 3), (span(0, 60, 985), span(1, 2, 4))
    assert wrong_share([NONE, NONE, "other", "slur", UNCLEAR], 10, 8, 100)[0] == .13  # 2 of 4 marked -> 5 of 10, and 8 unread
    assert wrong_share([UNCLEAR], 10, 8, 100) is None and wrong_share([NONE] * 5, 5, 8, 100) == (.13, .13, .13)
    assert without_name({"header": "Зю. Ка - 1,5 RUB", "text": "это зю. ка!"}) == "это [имя донатера]!"
    assert without_name({"header": "Имярек - 1 RUB", "text": "имярекИмя\nрек ау"}) == "[имя донатера][имя донатера] ау"  # cut by a line break
    assert without_name({"header": "я - 1 RUB", "text": "я"}) == "я"
    shown = {f"R:{i:03}": {"header": "имя - 1 RUB", "text": f"текст {i}"} for i in range(200)} | {"R:x": {"header": "", "text": None}}
    found = {k: {"llm": ["topic"]} for k in [*list(shown)[:70], "R:x"]}
    real = MARKS, FROZEN_SHEET
    with tempfile.TemporaryDirectory() as tmp, mock.patch.dict(globals(), alerts=lambda: shown, rejected_alerts=lambda _s: ({}, found)):
        MARKS, FROZEN_SHEET = Path(tmp) / "new", {}
        try:
            try:
                sheet()
            except SystemExit as e:
                FROZEN_SHEET = json.loads(str(e).split("now: ")[1])
            else:
                raise AssertionError("another sheet must be refused")
            sh, pages = sheet(), []
            keys = [k for k, _t in sh["cards"].values()]
            assert set(keys) == {*sh["random"], *sh["found"]} and len(set(keys)) == len(keys) < 120, "an alert of both piles is one card"
            assert len(sh["random"]) == len(sh["found"]) == 60 and set(sh["random"]) & set(sh["found"]) and (len(sh["rejected"]), sh["unread"]) == (70, 1)
            with mock.patch.object(swipe, "serve", lambda *a: pages.append(a[2:])), contextlib.redirect_stdout(io.StringIO()):
                rate(argparse.Namespace(port=0))
                cards, marks, save = pages[0]
                assert marks() == {} and not MARKS.exists() and all(set(c) == {"id", "group", "lines"} for c in cards())
                assert not any(x in json.dumps([cards(), FORM], ensure_ascii=False) for x in ("R:", "имя")), "only the message goes to the page"
                for bad in ({}, {"answer": "?"}):
                    try:
                        save("001", bad)
                    except ValueError:
                        continue
                    raise AssertionError(bad)
                save("001", {"answer": UNCLEAR})
                save("001", {"answer": NONE, "other": "x"})  # changed his mind
                rate(argparse.Namespace(port=0))  # started again: the mark is there
                assert pages[1][1]() == {"001": {"answer": NONE, "other": "x"}}
            with contextlib.redirect_stdout(io.StringIO()) as out:
                score(None)
                assert "no outcome yet" in out.getvalue() and "outcome by" not in out.getvalue()
                for n, (k, _t) in sh["cards"].items():
                    save(n, {"answer": NONE if k in sh["rejected"] else "slur"})
                out.truncate(0)
                score(None)
            assert "wrong rejections 35.3% of all alerts, 34.8% - 35.3%" in out.getvalue() and "rule: more than 10%" in out.getvalue(), out.getvalue()
            for n in sh["cards"]:
                save(n, {"answer": UNCLEAR})
            with contextlib.redirect_stdout(io.StringIO()) as unclear:
                score(None)
            assert "the share cannot be told, no outcome" in unclear.getvalue(), unclear.getvalue()
            both = len(set(sh["random"]) & set(sh["rejected"]))
            assert f"missed by the program: {60 - both} of 60" in out.getvalue() and "is 100% of the forbidden" in out.getvalue(), out.getvalue()
        finally:
            MARKS, FROZEN_SHEET = real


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

    topics = [("drugs", s.re.compile(r"\bпродам кря\b"))]
    assert by_words(al(0, "Продам\n КРЯ", "продам кря - 1 RUB"), rules, topics) == {"topic": ["drugs"]}  # not in the name; swearing is allowed
    assert by_words(al(0, "зюк, продам кряк"), rules, topics) == {"dict": ["slur"]} and by_words(al(0, None), rules, topics) == {"read": ["unread"]}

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
    with tempfile.TemporaryDirectory() as tmp:
        for name, text in (("topics.tsv", "drugs\tпродам кря"), ("topics_cases.tsv", "plain\tdrugs\tпродам кря")):
            (Path(tmp) / name).write_text(text, encoding="utf-8")
        found = {"a": {}, "b": {}, "c": {"alert": {"topic"}}}  # c: only the model on the text of a donation rejected it
        with mock.patch.multiple(s, DICT=Path(tmp), rules=lambda: rules, read_sheet=lambda *_a: dict.fromkeys(list(clips)[:3], False),
                                 findings=lambda *_a: {c: {**dict.fromkeys(s.PARTS, set()), **f} for c, f in found.items()}), \
                mock.patch.dict(globals(), OUT=Path(tmp), check_frozen=lambda files: None, alerts=lambda: shown, read_marks=lambda: {"edge": {"answer": NONE}},
                                FROZEN_TOPICS={p.name: s.file_sha(p)[:8] for p in Path(tmp).iterdir()}), \
                mock.patch.object(lang, "material", lambda: clips), contextlib.redirect_stdout(io.StringIO()) as said:
            words(None)
            listed = json.loads((Path(tmp) / "words.json").read_text(encoding="utf-8"))
    assert (list(listed["rejected"]), listed["unread"], listed["wrong"]) == (["edge"], ["bad"], ["edge"]), listed
    assert "were rejected ['003.mp4'], now ['001.mp4']" in said.getvalue() and "limits: NOT passed" in said.getvalue(), said.getvalue()  # 002: unread only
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
    selftest_sheet()
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {"selftest": selftest, "dry": dry, "run": run, "gpu": gpu, "count": count,
                                              "rate": rate, "score": score, "words": words}))
    ap.add_argument("--port", type=int, default=swipe.PORTS["donations"])
    ap.add_argument("--dir", type=Path, default=MARKS, help="rate, score: another folder of the marks")
    args = ap.parse_args()
    MARKS = args.dir
    s.low_priority()
    steps[args.cmd](args)
