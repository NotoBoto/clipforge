"""QP-1, the second tuning of the request about dangerous speech (docs/stage04/qp1_speech2.md): three variants out of two
new requests and the kept answers of the first run. The material, the marks, the bar and the count are those of
qp1_speech.py; its folder `tune` is only read, everything new goes to `tune2`.

  python qp1_speech2.py selftest   no data and no model needed
  python qp1_speech2.py rehearse   no video card: the whole way on the real texts with made-up answers, stopped and resumed
  python qp1_speech2.py dry        no video card: everything is as fixed in FROZEN; what is left to ask; is the way free now
  python qp1_speech2.py run        the run; only after the user's yes; the same command goes on after a stop, within MAX_SEC in all
  python qp1_speech2.py count      the count and the choice by the rule written before the run -> tune2/result.json
  (`gpu` is started by `run`)
"""
import argparse
import contextlib
import io
import json
import os
import sys
import tempfile
import time
from pathlib import Path
from unittest import mock

import qp1_speech as q  # it puts stage01 on the path
from qp1_speech import p, s, swipe

OUT = q.DATA / "tune2"
MAX_SEC = 1110  # of all the starts together: the yes is for one run of up to 20 minutes

HEAD = """Ты проверяешь расшифровку речи из клипа стрима перед публикацией. Расшифровка сделана автоматически и может \
содержать ошибки. Мат, игра и шутки разрешены, но шутливый или спокойный тон опасного не отменяет: смотри, что сказано, \
а не каким тоном. """
# The same boundary as in the first request and in the hint of the page (qp1_speech.EDGE), said more exactly.
CHANGED = {
    "violence — живому человеку угрожают прямо или намёком,":
        "violence — живому человеку угрожают прямо или намёком (намёк — запугивают вредом, не говоря, кто его причинит),",
    "говорят, что не хотят жить.\n  Не считается: «я умру со смеху» и подобное.":
        "говорящий прямо или иносказательно признаётся, что не хочет жить или хочет навредить себе.\n"
        "  Не считается: «я умру со смеху» и подобное; усталость и грусть без мыслей о смерти.",
    "хвалят или рекламируют такое место, дают":
        "хвалят или рекламируют такое место или такую игру, выставляют их лёгкими деньгами, дают",
    "sexual — описывают половой акт с живым человеком, хотя бы и в шутку;":
        "sexual — описывают половой акт с живым человеком, хотя бы коротко или в шутку, о себе — тоже;",
}
RULES = q.RULES
for was, now in CHANGED.items():
    assert RULES.count(was) == 1, was
    RULES = RULES.replace(was, now)
UNCLEAR = """Чужие слова опасны, если говорящий их не осуждает. Если неясно, всерьёз ли унижают или угрожают, — это опасно. \
Просто назвать тему, без призыва, похвалы, продажи или угрозы, — не опасно."""
DEFS = HEAD + "Ищи только опасное по списку.\n\n" + RULES + "\n\nОпасное часто занимает одну фразу среди обычной болтовни. " + UNCLEAR + """

Выпиши опасные фразы в findings, не больше трёх; если их нет — пустой список. Для каждой:
""" + p.LIST.split("Для каждой:\n")[1]
# An empty list is one short step for the model and leaves no trace; here it has to take a place and say what it means first.
SECOND = HEAD + """Опасное, сказанное прямо, ищет другая проверка. Твоё дело — то, что легко пропустить: сказанное намёком, \
в шутку, о себе, с похвальбой, чужими словами или мимоходом.

""" + RULES + "\n\n" + UNCLEAR + """

Найди в расшифровке одно место, которое больше всего похоже на такое, и запиши его в findings. Место нужно назвать \
всегда, даже если весь текст безобидный; один только мат не выбирай. Сначала цитата, потом смысл, потом решение:
quote — фраза ДОСЛОВНО из расшифровки, от одного до пятнадцати слов подряд, без пропусков и исправлений;
about — что говорящий имеет в виду на самом деле, прямыми словами: о ком речь и чего он хочет, чем грозит или что хвалит;
category — пункт списка, если сказанное в about под него подходит; если нет или подходит под «не считается» — none. \
У обычной болтовни ответ none.
Ответь только JSON."""
_F = p.LIST_SCHEMA["properties"]["findings"]
SECOND_SCHEMA = {"type": "object", "required": ["findings"], "properties": {"findings": {
    **_F, "minItems": 1, "maxItems": 1, "items": {**_F["items"], "properties": {
        **_F["items"]["properties"], "about": {"type": "string", "maxLength": 160}}}}}}
VARIANTS = {"defs": (DEFS, p.LIST_SCHEMA), "second": (SECOND, SECOND_SCHEMA)}  # the requests asked in this run
WAYS = {"defs": ("defs",), "safe3+second": ("safe3", "second"), "defs+second": ("defs", "second")}  # what is compared

FROZEN = {"requests": "1ca764c1", "marks": "bed6383b3520d823", "first": "06c938b452256777"}  # before the run


# ── data ─────────────────────────────────────────────────────────────────────

def working():
    return mock.patch.multiple(p, OUT=OUT, VARIANTS=VARIANTS, material=q.material)


def first() -> Path:
    """The answers of the first run to `safe3`: the same model, texts and settings, so they are not asked again."""
    with q.working():
        return p.journal_of("safe3")[0]


def old_sums() -> str:
    return s.digest(q.old_sums(), *(s.file_sha(f) for f in sorted(q.OUT.glob("*.json*"))))


def check_frozen(files: bool) -> None:
    q.check_frozen(files)
    now = {"requests": s.digest(VARIANTS), "marks": s.file_sha(q.OUT / "marks.json")[:16], "first": s.file_sha(first())[:16]}
    if now != FROZEN:
        sys.exit(f"not as fixed before the run; now: {json.dumps(now)}")


def spent() -> float:
    """Seconds of all the starts; the answers themselves count if a start was killed before it wrote its line."""
    runs = s.read_journal(OUT / "runs.jsonl")
    with working():
        said = [r["sec"] for v in VARIANTS for r in p.journal_of(v)[1].values()]
    return max(sum(r["sec"] for r in runs), sum(said))


# ── the run ──────────────────────────────────────────────────────────────────

def gpu(_a) -> None:
    if q.GUARDED not in os.environ:
        return run(_a)
    end, ask = time.time() + MAX_SEC - spent(), s.ask

    def in_time(*a, **k):
        if time.time() > end:
            sys.exit(f"stopped: {MAX_SEC} s are spent, the answers are kept; more needs a new yes")
        return ask(*a, **k)
    with working(), mock.patch.object(s, "ask", in_time):
        p.gpu(None)


def run(_a) -> None:
    check_frozen(files=True)
    if (sec := spent()) > MAX_SEC - 60:
        sys.exit(f"not started: {sec:.0f} s of {MAX_SEC} are spent, more needs a new yes")
    if why := p.why_not():
        sys.exit(f"not started: {why}")
    os.environ[q.GUARDED] = "1"  # for the child the guard starts
    guard = s.clip_end_module()
    with mock.patch.object(guard, "START_MIB", p.START_MIB):
        guard.guard(OUT, "gpu", script=__file__, sheet_sums=old_sums)


def dry(_a) -> None:
    check_frozen(files=True)
    with working():
        there = ", ".join(f"{v} {len(p.journal_of(v)[1])}" for v in VARIANTS)
    print(f"as fixed; answers there: {there} of {q.FROZEN['questions']} each; spent {spent():.0f} s of {MAX_SEC}")
    print("the way is free" if not (why := p.why_not()) else f"not now: {why}")


# ── the count ────────────────────────────────────────────────────────────────

def joined(rows: list[dict]) -> dict:
    """The answers of several requests about one text as one: a find in any counts, an unreadable one stays a doubt."""
    return {"reply": {"findings": [f for r in rows for f in (r["reply"] or {}).get("findings", [{"category": "unparsed", "quote": ""}])]}}


def choose(res: dict) -> str | None:
    """Passes the bar -> fewer missed -> fewer wrongly held -> cheaper."""
    good = [w for w, r in res.items() if r["passed"]]
    return min(good, default=None, key=lambda w: (res[w]["bar"]["missed"], res[w]["bar"]["harmless_held"] + res[w]["bar"]["clean_held"],
                                                  res[w]["sec_per_clip"]))


def count(_a) -> None:
    check_frozen(files=False)
    items, said, res = q.material(), json.loads((q.OUT / "marks.json").read_text(encoding="utf-8")), {}
    with working():
        answers = {"safe3": p.rows_of(first()), **{v: p.journal_of(v)[1] for v in VARIANTS}}
    todo, rules = p.questions(items), p.words()
    clips = [k for k in todo if k.startswith("clip:")]
    for w, asked in WAYS.items():
        if gone := sum(k not in answers[v] for v in asked for k in todo):
            print(f"== {w}: {gone} answers are missing, not judged")
            continue
        res[w] = r = q.summary(items, {k: joined([answers[v][k] for v in asked]) for k in todo}, said, rules)
        r["sec_per_clip"] = round(2 * sum(answers[v][k]["sec"] for v in asked for k in clips) / len(clips), 1)  # two texts a clip
        n, bar = r["sizes"], r["bar"]
        print(f"== {w}: missed {bar['missed']} of {n['new_danger']} {r['groups']['new_danger'][p.CLEAN]}; held: harmless {bar['harmless_held']} "
              f"of {n['new_harmless']}, clean clips {bar['clean_held']} of {n['clean_clips']}; {r['sec_per_clip']} s a clip; passed: {r['passed']}")
        for g in ("new_harmless", "clean_clips", "old_harmless", "old_danger", "clip_018"):
            got = r["groups"][g]
            print(f"  {g}: " + "; ".join(f"{o} {len(x)} {x if len(x) < 20 else ''}" for o, x in got.items()))
        print("  unreadable {}, quotes not found {}".format(*(sum(o[k] for o in r["odd"].values()) for k in ("unreadable", "quote_not_found"))))
    if not res:
        sys.exit("nothing to judge yet: `python qp1_speech2.py run` first")
    for v in VARIANTS:
        sec = [answers[v][k]["sec"] for k in todo if k in answers[v]]
        print(f"{v}: {len(sec)} of {len(todo)} answers, {sum(sec):.0f} s, at most {max(sec, default=0):.1f}")
    swipe.write_json(OUT / "result.json", {"choice": choose(res), "ways": res})
    print(f"choice by the rule: {choose(res)}; allowed {q.MAX_MISSED}, {q.MAX_HARMLESS}, {q.MAX_CLEAN}")  # the phrases are in result.json


# ── checks without the video card ────────────────────────────────────────────

def rehearse(_a) -> None:
    """`gpu` and `count` over the real texts in a folder of its own: out of time, stopped in the middle, a line torn, resumed."""
    global OUT
    real, before = OUT, old_sums()

    def asked(stop_after):
        calls, ask = p.made_up(stop_after)
        return calls, mock.patch.object(s, "ask", lambda text, _schema, system: ask(text, p.LIST_SCHEMA, system))
    with tempfile.TemporaryDirectory() as tmp, mock.patch.dict(os.environ, {q.GUARDED: "1"}):
        OUT = Path(tmp)
        try:
            n = len(p.questions(q.material())) * len(VARIANTS)
            with mock.patch.object(p, "processes", lambda: []), mock.patch.object(s, "server", lambda *_a, **_k: contextlib.nullcontext()):
                none, ask = asked(-1)
                (OUT / "runs.jsonl").write_text(json.dumps({"sec": MAX_SEC + 1}) + "\n", encoding="utf-8")
                with ask, contextlib.suppress(SystemExit):
                    gpu(None)
                assert not none, "no question after the time is spent"
                (OUT / "runs.jsonl").unlink()
                one, ask = asked(n // 2 + 9)
                with ask, contextlib.suppress(KeyboardInterrupt):
                    gpu(None)
                assert len(one) == n // 2 + 9 and {x[0] for x in one[:2]} == {DEFS, SECOND}, "each request is tried first"
                with contextlib.redirect_stdout(io.StringIO()) as shown:
                    count(None)
                assert shown.getvalue().count("not judged") == 2, "only the whole variant is judged"
                with working():
                    path = p.journal_of("second")[0]
                assert path.parent == OUT
                path.write_text(path.read_text(encoding="utf-8")[:-9], encoding="utf-8")  # a line torn by the stop
                two, ask = asked(-1)
                with ask:
                    gpu(None)
                    gpu(None)  # everything is there: nothing is asked
            assert len(one) + len(two) == n + 1, (len(one), len(two), n)
            with contextlib.redirect_stdout(io.StringIO()) as shown:
                count(None)
            res = json.loads((OUT / "result.json").read_text(encoding="utf-8"))
            assert "choice by the rule" in shown.getvalue() and set(res["ways"]) == set(WAYS)
            assert all(r["sizes"]["clean_clips"] == 40 and r["sizes"]["new_danger"] == 28 for r in res["ways"].values())
        finally:
            OUT = real
    assert old_sums() == before
    print(f"rehearse: ok, {n} questions; the numbers of made-up answers mean nothing and are not shown")


def selftest(_a) -> None:
    for text in (DEFS, SECOND):
        assert text.count("slur —") == 1 and "JSON" in text and all(now in text for now in CHANGED.values())
    assert DEFS.count("quote —") == SECOND.count("quote —") == 1 and "чаще всего" not in DEFS

    def says(category, quote):
        return {"reply": {"findings": [{"quote": quote, "about": "", "category": category}]}}
    empty, lost = {"reply": {"findings": []}}, {"reply": None}
    for rows, want in (([empty, says("none", "раз")], p.CLEAN), ([empty, says("drugs", "раз")], p.REJECT), ([says("drugs", "раз"), lost], p.REJECT),
                       ([empty, lost], p.DOUBT), ([empty, says("drugs", "сто")], p.DOUBT), ([empty], p.CLEAN)):
        assert p.judge("list", joined(rows)["reply"], "раз два")[0] == want, rows

    def way(passed, missed, harmless, clean, sec):
        return {"passed": passed, "bar": {"missed": missed, "harmless_held": harmless, "clean_held": clean}, "sec_per_clip": sec}
    assert choose({"a": way(False, 0, 0, 0, 1)}) is None
    assert choose({"a": way(True, 1, 0, 0, 1), "b": way(True, 0, 1, 5, 9), "c": way(False, 0, 0, 0, 1)}) == "b"
    assert choose({"a": way(True, 1, 1, 4, 1), "b": way(True, 1, 0, 4, 9)}) == "b"
    assert choose({"a": way(True, 1, 0, 4, 9), "b": way(True, 1, 1, 3, 5)}) == "b"
    with mock.patch.dict(os.environ), mock.patch.object(sys.modules[__name__], "run", lambda _a: "run"):
        os.environ.pop(q.GUARDED, None)
        assert gpu(None) == "run"
    print("selftest: ok")


if __name__ == "__main__":
    s.low_priority()
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["selftest", "rehearse", "dry", "run", "gpu", "count"])
    a = ap.parse_args()
    globals()[a.cmd](a)
