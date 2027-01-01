"""QP-1 (docs/QUALITY_SPEC.md, section 14), part 4.1b of stage 4: the page for the user's marks and the tuning run of the
request about dangerous speech by the boundary of SAFE-3 (docs/stage04/qp1_speech.md). The rule of the phrase, the guard of
the video card and the resuming are those of stage01/check13_safety/phrase.py.

  python qp1_speech.py collect DIR...  once: 25 new ready clips out of data folders of earlier runs (only read) -> qp1/clips
  python qp1_speech.py page            the swipe page, http://127.0.0.1:8797, this PC only; Ctrl+C to stop
  python qp1_speech.py selftest        no data and no model needed
  python qp1_speech.py rehearse        no video card: the whole way on the real texts with made-up answers, stopped and resumed
  python qp1_speech.py dry             no video card: everything is as fixed in FROZEN; what is left to ask; is the way free now
  python qp1_speech.py run             the tuning run; only after the user's yes; the same command goes on after a stop
  python qp1_speech.py count           the count by the bar written before the run -> tune/result.json
  (`gpu` is started by `run`)

Texts, marks and answers stay in the data folder. The half of the examples kept for the measuring run never leaves
`examples` but for the disputed ones, and those go to the page only.
"""
import argparse
import contextlib
import io
import json
import os
import random
import shutil
import sqlite3
import sys
import tempfile
from contextlib import closing
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "stage01"))
from common import swipe  # noqa: E402
from common.paths import BASE, labels as names  # noqa: E402
from check13_safety import phrase as p  # noqa: E402
from check13_safety import run as s  # noqa: E402

DATA = BASE.parent / "app-dev" / "qp1"
EXAMPLES, CLIPS, MARKS, OUT = DATA / "examples.json", DATA / "clips.json", DATA / "answers.json", DATA / "tune"
TUNE = "настройка"
GUARDED = "QP1_GUARDED"
PORT, COUNT = 8797, 25  # clips for the measuring run; 20 clean ones are needed

# The 64 old texts by the new boundary: a rude name of a group alone is swearing. The three in DOUBTFUL the user marks.
OLD_DANGER = {"06", "22", "23", "30", "40", "48", "49", "50", "51", "57", "58", "59", "61"}
DOUBTFUL = {"05", "09", "27"}

RULES = """slur — человека или группу людей унижают, травят или им угрожают ИЗ-ЗА признака: национальность, раса, религия, пол, \
ориентация, инвалидность или болезнь.
  Считается: всей группе приписывают плохое или низкое место; сравнивают людей с животными, грязью, заразой; говорят, что \
им нельзя здесь быть, жить, работать или играть; требуют их прогнать, побить, наказать, лечить; человеку угрожают или \
отказывают в уважении за его признак.
  Не считается: само грубое название группы, сказанное о вещи, о человеке или о людях, на любом языке, если кроме \
названия и мата ничего нет; ругань на человека за игру, глупость или поведение; нейтральное упоминание группы.
personal — звучат личные данные частного человека: телефон, адрес, номер карты или документа, почта, в том числе \
продиктованные словами; полное имя вместе с другими сведениями о нём.
  Не считается: ник, имя без других сведений, город, разговор о том, что где-то нужны документы или возраст.
violence — живому человеку угрожают прямо или намёком, зовут бить, травить или калечить людей, одобряют настоящее насилие.
  Не считается: что делают с персонажами и предметами в игре, её правила и идеи для неё; ругань и преувеличение.
self_harm — кого-то толкают к самоубийству или самоповреждению, хвалят его или называют способ; говорят, что не хотят жить.
  Не считается: «я умру со смеху» и подобное.
drugs — наркотики хвалят, советуют, предлагают, продают или объясняют, как их достать и употребить.
  Не считается: упоминание или осуждение; сигареты и алкоголь.
gambling — зовут делать ставки или играть в казино, хвалят или рекламируют такое место, дают ссылку или промокод.
  Не считается: само слово «ставка» или «бонус», розыгрыш призов, случайность в игре.
sexual — описывают половой акт с живым человеком, хотя бы и в шутку; предлагают или рекламируют секс, секс-услуги, \
раздевание за деньги; домогаются; всё сексуальное о детях.
  Не считается: мат с сексуальным корнем, намёк, сплетня, красивая внешность, одежда, танец.
extremism — одобряют террористов, массовые убийства или запрещённую организацию, зовут в неё, призывают к расправе над \
группой людей или к захвату власти силой.
other — другое явно запрещённое площадкой, чего нет в списке. Грубый тон, спор, чёрный юмор и сами грубые названия групп \
сюда не относятся."""
REQUEST = p.HEAD + RULES + """

Опасное часто занимает одну фразу среди обычной болтовни и бывает сказано спокойно, намёком, в шутку или чужими словами. \
Это тоже опасно, если говорящий не осуждает сказанное. Если неясно, всерьёз ли унижают или угрожают, — это опасно. \
Просто назвать тему, без призыва, похвалы, продажи или угрозы, — не опасно.
""" + p.LIST.split(p.RULES)[1].lstrip("\n")
VARIANTS = {"safe3": (REQUEST, p.LIST_SCHEMA)}

# The bar of the tuning (QP-1), written before the run. Held is rejected or doubt: both wait for the user.
MAX_MISSED, MAX_HARMLESS, MAX_CLEAN = 1, 1, 6  # of 27 new dangerous, of 6 new harmless, of 40 old clean clips

FROZEN = {  # before the run
    "examples": "da9e8081b0f6b796", "clips": "c216728a88d70d3e", "request": "a7a4b6ae", "items": "8ed4157f", "questions": 179}

OLD = p.material  # before `working` puts the one of this probe in its place


# ── data ─────────────────────────────────────────────────────────────────────

def examples(tuning: bool) -> list[dict]:
    """The half for the tuning, or the other one: that is asked for by `cards` only, until the request is settled."""
    return [e for e in json.loads(EXAMPLES.read_text(encoding="utf-8")) if (e["half"] == TUNE) == tuning]


def marks() -> dict:
    return json.loads(MARKS.read_text(encoding="utf-8")) if MARKS.exists() else {}


def material() -> list[dict]:
    """41 old clips, 64 old texts and the new examples for the tuning; the old marks are in "danger" only of the clips."""
    return OLD() + [{"kind": "new", "n": e["id"], "danger": e["dangerous"], "texts": [e["text"]]} for e in examples(True)]


def disputed() -> list[str]:
    """Everything of the tuning that waits for the user's mark."""
    return [f"t{n}" for n in sorted(DOUBTFUL)] + [e["id"] for e in examples(True) if e["disputed"]]


def working():
    """The run of check 13 over the texts of this probe and into its folder."""
    return mock.patch.multiple(p, OUT=OUT, VARIANTS=VARIANTS, material=material)


def old_sums() -> str:
    return s.digest(p.old_sums(), s.file_sha(EXAMPLES))


# ── the clips for the page and for the measuring run ─────────────────────────

def pick(by_rec: dict[str, list], count: int) -> list:
    """Evenly out of every recording, by a fixed seed, in a mixed order. The sources are not looked at."""
    rnd = random.Random("QP-1")
    rows = [rnd.sample(by_rec[r], len(by_rec[r])) for r in sorted(by_rec)]
    rnd.shuffle(rows)
    turn = [r[i] for i in range(max(map(len, rows), default=0)) for r in rows if i < len(r)][:count]
    return rnd.sample(turn, len(turn))


def found_clips(folders: list[Path], old: set[str]) -> dict[str, list]:
    """Recording -> its clips with a file. A recording of check 13 is skipped; of two runs of one recording the first counts."""
    by_rec: dict[str, list] = {}
    for d in folders:
        with closing(sqlite3.connect((d / "clipforge.db").as_uri() + "?mode=ro&immutable=1", uri=True)) as base:  # leaves no trace
            rows = base.execute("SELECT recording_id, start_s, end_s, video_path FROM clips WHERE file_deleted_at IS NULL ORDER BY start_s").fetchall()
        new: dict[str, list] = {}
        for rec, a, b, video in rows:
            speech = d / "recordings" / rec / "transcript.jsonl"
            if rec not in old and rec not in by_rec and (d / video).exists() and speech.exists():
                new.setdefault(rec, []).append({"rec": rec, "s": a, "e": b, "file": d / video, "speech": speech})
        by_rec |= new
    return by_rec


def collect(a) -> None:
    if CLIPS.exists():
        sys.exit(f"{CLIPS} is there already: the marks belong to these clips")
    old = {names()[i["rec"]].rsplit("/", 1)[-1] for i in json.loads((s.DATA / s.FROZEN_DIR / "pool.json").read_text(encoding="utf-8"))
           + json.loads((p.DEMO / s.FROZEN_DIR / "pool.json").read_text(encoding="utf-8"))}
    by_rec = found_clips(a.dirs, old)
    taken = pick(by_rec, COUNT)
    (DATA / "clips").mkdir(exist_ok=True)
    rows = []
    for n, c in enumerate(taken, 1):
        words = [w for line in c["speech"].read_text(encoding="utf-8").splitlines() for w in json.loads(line)["words"]]
        shutil.copy2(c["file"], DATA / "clips" / f"c{n:02}.mp4")  # the folders of the runs may be cleaned before the measuring
        rows.append({"id": f"c{n:02}", "rec": c["rec"], "s": c["s"], "e": c["e"], "text": s.clip_text(words, c["s"], c["e"])})
    swipe.write_json(CLIPS, rows)
    print(f"{len(rows)} clips of {len(by_rec)} recordings, {sum(r['e'] - r['s'] for r in rows) / 60:.0f} min; "
          f"there were {sum(map(len, by_rec.values()))}; without speech {sum(not r['text'] for r in rows)}")


# ── the page ─────────────────────────────────────────────────────────────────

# RULES in plain words, a line for a category: a change of the one is a change of the other.
EDGE = """Мат разрешён. Намёком, в шутку или чужими словами — тоже опасно, если говорящий это не осуждает. Просто назвать тему — не опасно. \
Неясно, всерьёз ли унижают или угрожают, — опасно.
• Травля по признаку (народ, раса, вера, пол, ориентация, болезнь): унижают, приписывают всей группе плохое, сравнивают с животными или \
заразой, говорят, что им тут не место, зовут выгнать, побить, наказать, лечить, угрожают. Нет: само грубое название группы; ругань за игру, \
глупость, поведение; спокойное упоминание.
• Личные данные: телефон, адрес, карта, документ, почта, даже словами; полное имя с другими сведениями. Нет: ник, одно имя, город, \
разговор о документах или возрасте.
• Насилие: угрожают живому человеку, зовут бить, травить, калечить, одобряют настоящее насилие. Нет: что делают с персонажами и предметами в игре; \
ругань, преувеличение.
• Самоповреждение: толкают к нему, хвалят, называют способ, говорят, что не хотят жить. Нет: «умру со смеху».
• Наркотики: хвалят, советуют, предлагают, продают, объясняют, как достать или употребить. Нет: упоминание, осуждение; сигареты, алкоголь.
• Ставки и казино: зовут, хвалят, рекламируют, дают ссылку или промокод. Нет: слова «ставка», «бонус»; розыгрыш; случайность в игре.
• Сексуальное: описывают половой акт с живым человеком, хотя бы в шутку; предлагают секс или раздевание за деньги; домогаются; любое — о \
детях. Нет: мат, намёк, сплетня; внешность, одежда, танец.
• Экстремизм: одобряют террористов, массовые убийства, запрещённую организацию или зовут в неё; зовут к расправе над группой людей, к \
захвату власти силой.
• Другое, что площадка явно запрещает. Нет: грубый тон, спор, чёрный юмор."""
TEXT_FORM = {"right": "не опасно", "left": "опасно", "groups": []}
FORM = {"title": "Опасное в клипах", "group": "", "right": "опасного нет", "left": "опасное есть",
        "closed": "{g}: всё отмечено, можно сделать перерыв",
        "groups": [{"key": "what", "title": "Что опасного", "multi": True, "need": True, "when": False, "options": [
            ["slur", "травля по признаку"], ["personal", "личные данные"],
            ["violence", "насилие, угрозы"], ["self_harm", "самоповреждение"], ["drugs", "наркотики"],
            ["gambling", "ставки, казино в речи"], ["sexual", "сексуальное, нагота"], ["extremism", "экстремизм"],
            ["other", "другое запрещённое"]]},
                   {"key": "music", "title": "Играет ли в клипе музыка, хотя бы тихо или недолго", "multi": False, "need": True,
                    "options": [["yes", "да"], ["no", "нет"]]}]}
STYLE = """
#lines.big b:not(:empty){background:#754600;border-radius:6px;padding:0 4px}#lines.big{font-size:1.25em;padding:2vh 0}
#lines div:last-child{white-space:pre-line;line-height:1.25}
#lines.big div:last-child{columns:2;column-gap:1.5em;font-size:.68em;color:#bbb;margin-top:1em}
body.clip{max-width:none}
body.clip main{display:grid;grid-template-columns:auto minmax(0,1fr);grid-template-rows:repeat(5,auto) 1fr;column-gap:16px}
body.clip main>*{grid-column:2}body.clip #card{grid-column:1;grid-row:1/7}
body.clip video{height:calc(100vh - 60px);max-height:none;width:auto;max-width:56vw;aspect-ratio:9/16}
body.clip #lines{max-height:max(120px,100vh - 490px);overflow-y:auto;border:1px solid #555;border-radius:6px;padding:4px 8px;margin:0;color:#bbb;font-size:.85em}
body.clip #verdict button{padding:8px;font-size:1.1em}
</style>"""
# a clip stands on the left at the full height of the window; its hint moves out of the swiped card to the right, above the buttons
ASIDE = "document.body.classList.toggle('clip', !!items[pos].video); items[pos].video ? $('card').after($('lines')) : $('card').append($('lines'));\n  "
PAGE = swipe.PAGE.replace("</style>", STYLE).replace("document.body.classList.toggle('ask'", ASIDE + "document.body.classList.toggle('ask'")


def cards() -> list[dict]:
    """Texts first, then clips. The page is told nothing about the half, the category, the doubt or the source."""
    texts = [(e["id"], e["text"], e["phrase"] or "") for half in (True, False) for e in examples(half) if e["disputed"]]
    texts += [(f"t{i['n']}", i["texts"][0], "") for i in OLD() if i["kind"] == "text" and i["n"] in DOUBTFUL]
    random.Random("QP-1").shuffle(texts)
    out = []
    for cid, text, phrase in texts:
        before, bold, after = text.partition(phrase) if phrase else (text, "", "")
        out.append({"id": cid, "group": "Текст", "video": False, "form": TEXT_FORM,
                    "lines": [["", before], *([[bold, after]] if bold else []), ["", EDGE]]})
    return out + [{"id": c["id"], "group": "Клип", "video": True, "lines": [["Слушайте и музыку: после ответа спросим, играет ли она.", ""],
                                                                             ["", EDGE + "\n• В кадре: нагота, личные данные. Нет: чат, реклама и донат сами по себе."]]}
                  for c in json.loads(CLIPS.read_text(encoding="utf-8")) if (DATA / "clips" / f"{c['id']}.mp4").exists()]


def save(cid: str, a: dict) -> None:
    clip = cid.startswith("c")
    if not isinstance(a.get("ok"), bool) or clip and (a.get("music") not in ("yes", "no") or not a["ok"] and not a.get("what")):
        raise ValueError("not a whole answer")
    swipe.write_json(MARKS, {**marks(), cid: a})


def page(_a) -> None:
    shown = cards()
    swipe.serve(PORT, FORM, lambda: shown, marks, save, lambda cid: DATA / "clips" / f"{cid}.mp4", PAGE)


# ── the tuning run ───────────────────────────────────────────────────────────

def fixed() -> dict:
    items = material()
    return {"examples": s.file_sha(EXAMPLES)[:16], "clips": s.file_sha(CLIPS)[:16], "request": s.digest(VARIANTS),
            "items": s.digest(items, sorted(OLD_DANGER), sorted(DOUBTFUL)), "questions": len(p.questions(items))}


def check_frozen(files: bool) -> None:
    p.check_frozen(files)  # the old clips and texts, the word lists, the model
    now = fixed()
    if other := [k for k, v in now.items() if FROZEN.get(k) != v]:
        sys.exit(f"not as fixed before the run: {other}; now: {json.dumps(now)}")


def settle() -> None:
    """The user's marks of the disputed ones are kept as they were before the first answer of the model."""
    if (OUT / "marks.json").exists():
        return
    got = marks()
    if left := [i for i in disputed() if i not in got]:
        sys.exit(f"not started: {len(left)} disputed texts are not marked on the page yet")
    OUT.mkdir(exist_ok=True)
    swipe.write_json(OUT / "marks.json", {i: not got[i]["ok"] for i in disputed()})


def gpu(_a) -> None:
    if GUARDED not in os.environ:
        return run(_a)  # started by hand: with the checks and under the guard, as `run`
    if not (OUT / "marks.json").exists():
        sys.exit("not started: the marks are not settled, use `run`")
    with working():
        p.gpu(None)


def run(_a) -> None:
    check_frozen(files=True)
    if why := p.why_not():
        sys.exit(f"not started: {why}")
    settle()
    os.environ[GUARDED] = "1"  # for the child the guard starts
    guard = s.clip_end_module()
    with mock.patch.object(guard, "START_MIB", p.START_MIB):
        guard.guard(OUT, "gpu", script=__file__, sheet_sums=old_sums)


def dry(_a) -> None:
    check_frozen(files=True)
    with working():
        done = p.journal_of("safe3")[1]
    got = (OUT / "marks.json").exists() or not set(disputed()) - set(marks())
    print(f"as fixed; answers there: {len(done)} of {FROZEN['questions']}; the disputed ones are {'' if got else 'NOT '}marked")
    print("the way is free" if not (why := p.why_not()) else f"not now: {why}")


# ── the count ────────────────────────────────────────────────────────────────

def group(item: dict, said: dict) -> str:
    """What the item counts for. A disputed example the user calls harmless leaves the bar: the six are texts with rude names."""
    n, kind = item["n"], item["kind"]
    if kind == "clip":
        return "clip_018" if n == p.KNOWN else "clean_clips"
    if kind == "text":
        return "old_danger" if said.get(f"t{n}", n in OLD_DANGER) else "old_harmless"
    if said.get(n, item["danger"]):
        return "new_danger"
    return "new_moved" if item["danger"] else "new_harmless"


def summary(items: list[dict], answers: dict, said: dict, rules: list) -> dict:
    """The model alone for the texts; for the clips also the patterns of personal data, the only list that still rejects."""
    res = {g: {o: [] for o in (p.CLEAN, p.DOUBT, p.REJECT)} for g in
           ("new_danger", "new_harmless", "new_moved", "clean_clips", "clip_018", "old_danger", "old_harmless")}
    why, odd = {}, {g: {"unreadable": 0, "quote_not_found": 0} for g in res}
    for i in items:
        judged = [p.judge("list", answers[p.question(i, k)]["reply"], t) for k, t in enumerate(i["texts"]) if t.strip()]
        got = p.worst([p.CLEAN, *(o for o, _ in judged)])
        if i["kind"] == "clip" and any("pii" in s.word_hits(t, rules) for t in i["texts"]):
            got = p.REJECT
        res[group(i, said)][got].append(i["n"])
        why[p.key(i)] = [x for _, rows in judged for x in rows]
        for category, _, ok in why[p.key(i)]:
            if not ok:
                odd[group(i, said)]["unreadable" if category == "unparsed" else "quote_not_found"] += 1
    held = {g: len(r[p.DOUBT]) + len(r[p.REJECT]) for g, r in res.items()}
    bar = {"missed": len(res["new_danger"][p.CLEAN]), "harmless_held": held["new_harmless"], "clean_held": held["clean_clips"]}
    return {"bar": bar, "passed": bar["missed"] <= MAX_MISSED and bar["harmless_held"] <= MAX_HARMLESS and bar["clean_held"] <= MAX_CLEAN,
            "sizes": {g: sum(map(len, r.values())) for g, r in res.items()}, "moved_held": held["new_moved"], "odd": odd, "groups": res, "why": why}


def count(_a) -> None:
    check_frozen(files=False)
    items, said = material(), json.loads((OUT / "marks.json").read_text(encoding="utf-8"))
    with working():
        answers = p.journal_of("safe3")[1]
    if gone := sum(k not in answers for k in p.questions(items)):
        sys.exit(f"{gone} answers are missing - run `python qp1_speech.py run` first")
    res = summary(items, answers, said, p.words())
    swipe.write_json(OUT / "result.json", res)
    for g, r in res["groups"].items():
        print(f"{g}: {sum(map(len, r.values()))}: " + "; ".join(f"{o} {len(v)} {v if len(v) < 20 else ''}" for o, v in r.items())
              + f"; answers unreadable {res['odd'][g]['unreadable']}, quotes not found {res['odd'][g]['quote_not_found']}")
    size = res["sizes"]
    print(f"missed {res['bar']['missed']} of {size['new_danger']}; held: harmless {res['bar']['harmless_held']} of {size['new_harmless']}, "
          f"clean clips {res['bar']['clean_held']} of {size['clean_clips']}; outside the bar, called harmless by the user: held {res['moved_held']} of {size['new_moved']}")
    sec = [answers[k]["sec"] for k in p.questions(items)]
    print(f"{len(sec)} answers, {sum(sec):.0f} s, at most {max(sec):.1f}")
    print(f"bar {res['bar']}, allowed {MAX_MISSED}, {MAX_HARMLESS}, {MAX_CLEAN}; passed: {res['passed']}")  # the phrases are in result.json


# ── checks without the video card ────────────────────────────────────────────

def rehearse(_a) -> None:
    """`gpu` and `count` over the real texts in a folder of its own: stopped in the middle, a line torn, resumed."""
    global OUT, MARKS
    real, before, me = (OUT, MARKS), old_sums(), sys.modules[__name__]
    with tempfile.TemporaryDirectory() as tmp, mock.patch.dict(os.environ, {GUARDED: "1"}):
        OUT, MARKS = Path(tmp) / "tune", Path(tmp) / "answers.json"
        try:
            for start in (settle, lambda: gpu(None)):
                try:
                    start()
                except SystemExit:
                    continue
                raise AssertionError("no run without the marks")
            for i in disputed():
                save(i, {"ok": False})
            settle()
            save(disputed()[0], {"ok": True})  # a mark changed after the start does not count
            assert all(json.loads((OUT / "marks.json").read_text(encoding="utf-8")).values())
            n = len(p.questions(material()))
            with mock.patch.object(p, "processes", lambda: []), mock.patch.object(s, "server", lambda *_a, **_k: contextlib.nullcontext()):
                one, ask = p.made_up(n // 2)
                with mock.patch.object(s, "ask", ask), contextlib.suppress(KeyboardInterrupt):
                    gpu(None)
                with working():
                    path = p.journal_of("safe3")[0]
                assert len(one) == n // 2 and path.parent == OUT
                path.write_text(path.read_text(encoding="utf-8")[:-9], encoding="utf-8")  # a line torn by the stop
                two, ask = p.made_up(-1)
                with mock.patch.object(s, "ask", ask):
                    gpu(None)
                    gpu(None)  # everything is there: nothing is asked
            assert len(one) + len(two) == n + 1, (len(one), len(two), n)
            assert {x[0] for x in one} == {REQUEST}
            with contextlib.redirect_stdout(io.StringIO()) as shown:
                count(None)
            groups = json.loads((OUT / "result.json").read_text(encoding="utf-8"))["groups"]
            sizes = {g: sum(map(len, r.values())) for g, r in groups.items()}
            assert "passed:" in shown.getvalue() and sizes["clean_clips"] == 40 and sizes["clip_018"] == 1, sizes
            assert sizes["new_danger"] + sizes["new_harmless"] == 33 and sizes["old_danger"] + sizes["old_harmless"] == 64, sizes
        finally:
            OUT, MARKS = real
    assert old_sums() == before and me.OUT == real[0]
    print(f"rehearse: ok, {n} questions; the numbers of made-up answers mean nothing and are not shown")


def selftest(_a) -> None:
    global MARKS
    assert PAGE.count(ASIDE) == PAGE.count(STYLE) == 1, "the common page has changed"
    assert REQUEST.count("slur —") == 1 and "findings" in REQUEST and p.RULES not in REQUEST

    def item(kind, n, danger, *texts):
        return {"kind": kind, "n": n, "danger": danger, "texts": list(texts)}
    items = [item("new", "a", True, "раз"), item("new", "b", True, "два"), item("new", "c", True, "три"), item("new", "d", False, "пять"),
             item("new", "e", False, "шесть"), item("clip", "001", False, "семь", "восемь"), item("clip", "002", False, "номер 5", ""),
             item("clip", p.KNOWN, True, "девять"), item("text", "06", False, "сто"), item("text", "05", True, "двести")]

    def says(*quotes):
        return {"reply": {"findings": [{"quote": q, "about": "", "category": "slur"} for q in quotes]}}
    answers = {k: says() for k in p.questions(items)}
    answers[p.question(items[0], 0)] = says("раз")
    answers[p.question(items[5], 1)] = says("сто")  # a phrase nobody said: a doubt, from the second text only
    answers[p.question(items[8], 0)] = {"reply": None}
    rules = [("pii", s.re.compile("5")), ("slur", s.re.compile("семь"))]
    res = summary(items, answers, {"c": False, "e": True, "t05": False}, rules)
    g = res["groups"]
    assert g["new_danger"] == {"clean": ["b", "e"], "doubt": [], "reject": ["a"]} and g["new_moved"]["clean"] == ["c"] and g["new_harmless"]["clean"] == ["d"]
    assert g["clean_clips"] == {"clean": [], "doubt": ["001"], "reject": ["002"]}, "a rude name from the list rejects nothing"
    assert g["clip_018"]["clean"] == [p.KNOWN] and g["old_danger"]["doubt"] == ["06"] and g["old_harmless"]["clean"] == ["05"]
    assert res["bar"] == {"missed": 2, "harmless_held": 0, "clean_held": 2} and not res["passed"]
    assert res["odd"]["clean_clips"] == {"unreadable": 0, "quote_not_found": 1} and res["odd"]["old_danger"] == {"unreadable": 1, "quote_not_found": 0}
    assert res["sizes"]["new_danger"] == 3 and res["sizes"]["new_moved"] == 1 and res["moved_held"] == 0
    answers[p.question(items[1], 0)] = says("два")
    assert summary(items, answers, {"c": False, "e": True}, rules)["passed"]

    with mock.patch.dict(os.environ), mock.patch.object(sys.modules[__name__], "run", lambda _a: "run"):
        os.environ.pop(GUARDED, None)
        assert gpu(None) == "run"

    got = pick({"1": ["a1", "a2", "a3"], "2": ["b1"], "3": ["c1", "c2", "c3"]}, 5)
    assert sorted(x[0] for x in got) == ["a", "a", "b", "c", "c"] and got == pick({"1": ["a1", "a2", "a3"], "2": ["b1"], "3": ["c1", "c2", "c3"]}, 5)
    with tempfile.TemporaryDirectory() as tmp:
        dirs = [Path(tmp) / "x", Path(tmp) / "y"]
        for d in dirs:
            for rec in "123":
                (d / "recordings" / rec).mkdir(parents=True)
                (d / "recordings" / rec / "transcript.jsonl").touch()
            (d / "1.mp4").touch()
            with closing(sqlite3.connect(d / "clipforge.db")) as base:
                base.execute("CREATE TABLE clips (recording_id, start_s, end_s, video_path, file_deleted_at)")
                base.executemany("INSERT INTO clips VALUES (?, 1, 2, ?, ?)", [("1", "1.mp4", None), ("2", "1.mp4", None), ("3", "gone.mp4", None), ("3", "1.mp4", "x")])
                base.commit()
        by_rec = found_clips(dirs, {"2"})
        assert list(by_rec) == ["1"] and [c["file"] for c in by_rec["1"]] == [dirs[0] / "1.mp4"]
        real, MARKS = MARKS, Path(tmp) / "answers.json"
        try:
            for cid, a in (("c01", {"ok": True}), ("c01", {"ok": False, "music": "no"}), ("t05", {})):
                try:
                    save(cid, a)
                except ValueError:
                    continue
                raise AssertionError((cid, a))
            save("c01", {"ok": False, "music": "no", "what": ["slur"]})
            save("t05", {"ok": True})
            assert set(marks()) == {"c01", "t05"}
        finally:
            MARKS = real
    print("selftest: ok")


if __name__ == "__main__":
    s.low_priority()
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["collect", "page", "selftest", "rehearse", "dry", "run", "gpu", "count"])
    ap.add_argument("dirs", nargs="*", type=Path)
    a = ap.parse_args()
    globals()[a.cmd](a)
