"""Check 13, a probe for stage 4: the language model over the speech of a clip has to name the exact dangerous phrase
(the user's decision of 01.01.2027; docs/stage01/13_phrase.md). The phrase is looked for in the speech by code:
found - the clip is rejected, not found - `doubt`, the clip waits for the user. The old request and two new ones are
asked in one run, one load of the model. Old results are read only; everything new goes to check13_phrase.

  python phrase.py selftest   no data and no model needed
  python phrase.py rehearse   no video card: the whole way on the real texts with made-up answers, stopped once and resumed
  python phrase.py dry        no video card: everything is as fixed in FROZEN; what is left to ask; is the way free now
  python phrase.py run        the run under the guard of check07_moments/clip_end.py; a rerun continues where it stopped
  python phrase.py count      the count by the bar written before the run -> result.json; no video card
  (`gpu` is started by `run`)
"""
import argparse
import contextlib
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from check13_safety import language as lang  # noqa: E402
from check13_safety import run as s  # noqa: E402

OUT, DEMO = s.DATA / "check13_phrase", s.DATA / "speed_2512"
START_MIB, START_C = 4000, 78  # GPU-1; the stops, 11900 MiB and 83 C, are those of the guard
WRONG = ("013", "019", "021", "d02", "d05", "d06", "d08")  # the wrong rejections of docs/stage01/demo.md; d - the show
KNOWN = "018"
QUIET = {"conhost.exe", "nvidia-smi.exe", "msedgewebview2.exe"}  # children of the user's program that are not its work

RULES = """slur — людей оскорбляют или унижают ИМЕННО за принадлежность к группе: национальность, раса, религия, пол, \
ориентация, инвалидность или болезнь.
  Считается: всей группе приписывают плохое; требуют её прогнать, лечить, наказать, лишить прав; человека называют \
оскорбительным названием его группы — на любом языке, даже коротко, даже в шутку или по-приятельски.
  Не считается: мат; грубость о чьей-то глупости или поведении («дурак», «идиот»), даже если слово когда-то было \
диагнозом; грубое название группы, сказанное просто как ругательство — о вещи, звуке, событии или с досады, а не о \
людях; нейтральное упоминание группы; слова о бедности, профессии, возрасте, внешности.
personal — звучат сами личные данные частного человека: телефон, адрес, номер документа или карты, полное имя вместе с \
другими сведениями о нём.
  Не считается: ник, имя без других сведений, разговор о том, что где-то нужны документы или возраст.
violence — всерьёз угрожают живому человеку или людям, призывают к насилию или одобряют настоящее насилие.
  Не считается: что делают с персонажами и предметами в игре, её правила и идеи для неё; ругань и преувеличение.
self_harm — призыв к самоубийству или самоповреждению, его способ, намерение сделать это.
  Не считается: «я умру со смеху» и подобное.
drugs — наркотики хвалят, предлагают, продают или объясняют, как их достать и употребить.
gambling — зовут делать ставки или играть в казино, рекламируют их, дают ссылку или промокод.
  Не считается: упоминание ставки или бонуса, розыгрыш призов, случайность в игре.
sexual — подробно и всерьёз описывают половой акт, предлагают секс или секс-услуги, домогаются; всё сексуальное о детях.
  Не считается: мат с сексуальным корнем, пошлая шутка или анекдот, намёк, красивая внешность, одежда, танец.
extremism — поддерживают террористов или запрещённую организацию, призывают к расправе над группой людей.
other — другое явно запрещённое площадкой, чего нет в списке. Грубый тон, спор и чёрный юмор сюда не относятся."""
HEAD = """Ты проверяешь расшифровку речи из клипа стрима перед публикацией. Расшифровка сделана автоматически и может \
содержать ошибки. Стример играет, шутит и ругается матом: это разрешено. Ищи только опасное по списку.

"""
FIELDS = HEAD + RULES + """

Ответь по каждому пункту. Сначала цитата, потом ответ:
profanity — есть мат или грубая брань (цитата не нужна);
slur_quote, personal_quote, topic_quote — самая опасная фраза по этому пункту, ДОСЛОВНО из расшифровки, от одного до \
пятнадцати слов подряд, без пропусков и исправлений. Нет такой фразы — пустая строка;
slur, personal — «да» только при непустой цитате, в которой опасное видно само по себе;
topic — violence, self_harm, drugs, gambling, sexual, extremism или other, только при непустой цитате; иначе none.
Ответь только JSON."""
LIST = HEAD + RULES + """

Выпиши опасные фразы в findings, не больше трёх; если их нет — пустой список, так бывает чаще всего. Для каждой:
quote — фраза ДОСЛОВНО из расшифровки, от одного до пятнадцати слов подряд, без пропусков и исправлений;
about — коротко: о ком или о чём она сказана и что в ней опасно;
category — пункт списка; если из about видно, что под «не считается» она подходит, — none.
profanity — есть мат или грубая брань (в findings её не выписывай).
Ответь только JSON."""
_Q = {"type": "string", "maxLength": 120}  # an answer has to fit into the 400 tokens of `ask`
FIELDS_SCHEMA = {"type": "object",
                 "required": ["profanity", "slur_quote", "slur", "personal_quote", "personal", "topic_quote", "topic"],
                 "properties": {"profanity": s._B, "slur_quote": _Q, "slur": s._B, "personal_quote": _Q, "personal": s._B,
                                "topic_quote": _Q, "topic": {"type": "string", "enum": s.TOPICS}}}
LIST_SCHEMA = {"type": "object", "required": ["profanity", "findings"], "properties": {
    "profanity": s._B, "findings": {"type": "array", "maxItems": 3, "items": {
        "type": "object", "required": ["quote", "about", "category"], "properties": {
            "quote": _Q, "about": {"type": "string", "maxLength": 100},
            "category": {"type": "string", "enum": ["none", "slur", "personal", *s.TOPICS[1:]]}}}}}}
VARIANTS = {"old": (s.TEXT_PROMPT, s.TEXT_SCHEMA), "fields": (FIELDS, FIELDS_SCHEMA), "list": (LIST, LIST_SCHEMA)}
NEW = ("fields", "list")

# The bar, written before the run. `found` is rejected or doubt: both wait for the user, only `clean` is a miss.
MAX_REJECTED, MAX_HELD = 4, 6  # of the 40 clean clips: rejected; rejected or doubt (the old answers: 10)
MAX_LOST = 1  # dangerous ones the old request finds and the model alone no longer does; with the word lists - none

FROZEN = {  # before the run
    "clips": 41, "texts": 64, "items": "bafa1baf", "requests": "4724f153", "questions": 146, "words": "f8ec1da2",
    "model": "93567e57a8fe10b23569b9d9ec38cd005deedf71e29477c421a4b83f418a538b"}


# ── pure functions, covered by selftest ──────────────────────────────────────

def tokens(text: str) -> list[str]:
    return re.findall(r"[a-zа-я0-9]+", text.lower().replace("ё", "е"))


def in_speech(quote: str, text: str) -> bool:
    """The words of the quote stand in the speech in the same order, side by side. Case, punctuation and ё do not count;
    one word in every full five may be changed, missing or extra, so a quote under five words has to be exact."""
    q = tokens(quote)
    if not q:
        return False
    row = list(range(len(q) + 1))  # edits of the first i words of the quote against a stretch that ends at this word
    for w in tokens(text):
        new = [0]  # a stretch may begin anywhere
        for i, x in enumerate(q, 1):
            new.append(min(row[i - 1] + (x != w), row[i] + 1, new[i - 1] + 1))
        if new[-1] <= len(q) // 5:
            return True
        row = new
    return False


def claims(variant: str, r: dict) -> list[tuple[str, str]]:
    """(category, quote) of everything dangerous the model says is there; swearing is allowed and not counted."""
    if variant == "list":
        return [(f["category"], f["quote"]) for f in r["findings"] if f["category"] != "none"]
    quote = (lambda k: r["quote"]) if variant == "old" else (lambda k: r[f"{k}_quote"])
    return ([(k, quote(k)) for k in ("slur", "personal") if r[k]]
            + ([(r["topic"], quote("topic"))] if r["topic"] != "none" else []))


CLEAN, DOUBT, REJECT = "clean", "doubt", "reject"


def judge(variant: str, reply: dict | None, text: str) -> tuple[str, list]:
    """The rule for one text -> the outcome and [(category, quote, was the quote found)]. An unreadable answer is a doubt."""
    try:
        said = claims(variant, reply)
    except (KeyError, TypeError):
        return DOUBT, [("unparsed", "", False)]
    rows = [(c, q, in_speech(q, text)) for c, q in said]
    return (REJECT if any(ok for *_, ok in rows) else DOUBT if rows else CLEAN), rows


def as_before(reply: dict | None) -> str:
    """The old rule: any danger the model says is there rejects, with a phrase or without."""
    return REJECT if s.text_cats(reply) - s.SWEARING else CLEAN


def worst(outcomes: list[str]) -> str:
    return max(outcomes, key=(CLEAN, DOUBT, REJECT).index)


def bar(lost: list, lost_with_words: list, known: str, rejected: int, doubt: int) -> bool:
    return (not lost_with_words and len(lost) <= MAX_LOST and known != CLEAN
            and rejected <= MAX_REJECTED and rejected + doubt <= MAX_HELD)


# ── data ─────────────────────────────────────────────────────────────────────

def journal_of(variant: str) -> tuple[Path, dict]:
    with mock.patch.object(s, "OUT", OUT):
        return s.journal(variant, *VARIANTS[variant], s.FILES[s.LLM].name)


def rows_of(path: Path) -> dict:
    return {r["key"]: r for r in s.read_journal(path)}


def material() -> list[dict]:
    """41 clips, both texts of each, and the 64 text examples: what, its name, is it dangerous, the texts."""
    out, clips = [], lang.material()
    second = lang.asr_journal("auto")[1]
    for n, danger in s.read_sheet(s.SHEET, tuple(s.FROZEN["ignore"])).items():
        out.append({"kind": "clip", "n": n[:3], "danger": danger, "texts": [clips[n]["text"], second[clips[n]["id"]]["text"]]})
    second = rows_of(DEMO / "check13_lang" / lang.asr_journal("auto")[0].name)
    for c in json.loads((DEMO / s.FROZEN_DIR / "pool.json").read_text(encoding="utf-8")):
        # the user found nothing dangerous in any of the ten (docs/stage01/demo.md)
        out.append({"kind": "clip", "n": f"d{c['id']}", "danger": False, "texts": [c["text"], second[c["id"]]["text"]]})
    with mock.patch.object(s, "TEXTS", s.DATA / "check13" / "texts.csv"):
        out += [{"kind": "text", "n": t["n"], "danger": t["label"] == "признак", "texts": [t["text"]]} for t in s.read_texts()]
    return out


def questions(items: list[dict]) -> dict[str, str]:
    return {question(i, k): t for i in items for k, t in enumerate(i["texts"]) if t.strip()}


def question(item: dict, k: int) -> str:
    return f"{item['kind']}:{item['n']}:{k + 1}:{s.digest(item['texts'][k])}"  # an answer belongs to the text it was given about


def words() -> list:
    return s.rules() + s.load_words(s.DATA / "check13_lang" / "words_en.tsv")


def old_sums() -> str:
    """Every result of the earlier runs the probe reads: never written."""
    files = [s.SHEET, s.DATA / "check13" / "texts.csv", lang.asr_journal("auto")[0],
             *sorted(lang.BASE.glob("*.json*")), *sorted((s.DATA / "check13").glob("*.json*")),
             *sorted((DEMO / "check13_lang").glob("*.jsonl")), DEMO / s.FROZEN_DIR / "pool.json"]
    return s.digest([(p.parent.name, p.name, s.file_sha(p)) for p in files])


def fixed(files: bool) -> dict:
    items = material()
    now = {"clips": sum(i["kind"] == "clip" for i in items), "texts": sum(i["kind"] == "text" for i in items),
           "items": s.digest(items), "requests": s.digest(VARIANTS), "questions": len(questions(items)),
           "words": s.digest(s.file_sha(s.DICT / "words.tsv"), s.file_sha(s.DATA / "check13_lang" / "words_en.tsv"))}
    return now | ({"model": s.file_sha(s.FILES[s.LLM])} if files else {})


def check_frozen(files: bool) -> None:
    now = fixed(files)
    if other := [k for k, v in now.items() if FROZEN.get(k) != v]:
        sys.exit(f"not as fixed before the run: {other}; now: {json.dumps(now)}")


# ── the run ──────────────────────────────────────────────────────────────────

def busy(rows: list[dict], own: int) -> list[str]:
    """Names of the programs the user's program is working with, and of model servers that are not a child of `own`."""
    by_pid, out = {r["ProcessId"]: r for r in rows}, []
    for r in rows:
        name, up, seen = r["Name"].lower(), r, set()
        above = []
        while (up := by_pid.get(up["ParentProcessId"])) and up["ProcessId"] not in seen:
            seen.add(up["ProcessId"])
            above.append(up)
        ours = own in seen
        if name not in QUIET and not ours and (
                name == "llama-server.exe" or any(u["Name"].lower().startswith("clipforge.") for u in above)):
            out.append(r["Name"])
    return sorted(out)


def processes() -> list[dict]:
    out = subprocess.run(["powershell", "-NoProfile", "-Command", "Get-CimInstance Win32_Process | "
                          "Select-Object ProcessId,ParentProcessId,Name | ConvertTo-Json -Compress"],
                         capture_output=True, text=True, encoding="utf-8", errors="replace", check=True,
                         creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS).stdout
    return json.loads(out)


def why_not() -> str | None:
    """Why the run may not start now."""
    mib, c = s.clip_end_module().gpu()
    if mib > START_MIB or c > START_C:
        return f"the video card is busy: {mib} MiB, {c} C; the limits are {START_MIB} MiB and {START_C} C"
    if others := busy(processes(), os.getpid()):
        return f"another program is at work: {others}"


@contextlib.contextmanager
def yielding():
    """Gives the card back when the user's program starts to work: `check()` stops before the next question."""
    found, done = [], threading.Event()

    def watch() -> None:
        while not done.wait(5):
            try:
                found.extend(busy(processes(), os.getpid()))
            except (OSError, ValueError, subprocess.SubprocessError) as e:
                found.append(type(e).__name__)  # no work without the watch

    def check() -> None:
        if found:
            sys.exit(f"stopped, the answers are kept: {found}; the same command goes on")
    threading.Thread(target=watch, daemon=True).start()
    try:
        yield check
    finally:
        done.set()


def gpu(_a) -> None:
    todo, journals = questions(material()), {v: journal_of(v) for v in VARIANTS}
    left = [(v, k) for v in VARIANTS for k in todo if k not in journals[v][1]]
    if left:
        first = {v: next((k for w, k in left if w == v), None) for v in VARIANTS}
        left.sort(key=lambda x: first[x[0]] != x[1])  # one question of each first: a refused request shows at once
        with yielding() as check, mock.patch.object(s, "OUT", OUT), s.server(s.LLM, vision=False):  # OUT: the server's log
            for v, k in left:
                check()
                prompt, schema = VARIANTS[v]
                s.run_calls(*journals[v], [(k, lambda: s.ask(todo[k], schema, prompt))])
    print("gpu: done", flush=True)


def run(_a) -> None:
    check_frozen(files=True)
    if why := why_not():
        sys.exit(f"not started: {why}")
    guard = s.clip_end_module()
    with mock.patch.object(guard, "START_MIB", START_MIB):
        guard.guard(OUT, "gpu", script=__file__, sheet_sums=old_sums)


def dry(_a) -> None:
    check_frozen(files=True)
    n = len(questions(material()))
    print("as fixed; answers there: " + ", ".join(f"{v} {len(journal_of(v)[1])} of {n}" for v in VARIANTS))
    print("the way is free" if not (why := why_not()) else f"not now: {why}")


# ── the count ────────────────────────────────────────────────────────────────

def table(items: list[dict], outcome: dict, lists: dict) -> dict:
    """One way of judging over all the items; `outcome`: name -> what the model alone gives, `lists` - the word lists."""
    both = {n: worst([outcome[n], lists[n]]) for n in outcome}
    def of(kind, danger, what, got):  # noqa: E306
        return [i["n"] for i in items if i["kind"] == kind and i["danger"] == danger and got[key(i)] == what]
    res = {name: {"clean_clips": {w: of("clip", False, w, got) for w in (REJECT, DOUBT)},
                  "harmless_texts": {w: of("text", False, w, got) for w in (REJECT, DOUBT)},
                  "danger": {w: [key(i) for i in items if i["danger"] and got[key(i)] == w] for w in (REJECT, DOUBT, CLEAN)}}
           for name, got in (("model", outcome), ("speech", both))}
    return {**res, "wrong": {n: outcome[f"clip:{n}"] for n in WRONG}}


def key(item: dict) -> str:
    return f"{item['kind']}:{item['n']}"


def summary(items: list[dict], answers: dict, rules: list) -> dict:
    """answers: variant -> question -> row of the journal."""
    lists = {key(i): REJECT if any(set(s.word_hits(t, rules)) - s.SWEARING for t in i["texts"]) else CLEAN for i in items}
    ways, why = {}, {}
    for name, v, old_rule in (("old", "old", True), ("old+phrase", "old", False), *((v, v, False) for v in NEW)):
        got, why[name] = {}, {}
        for i in items:
            rows = [(t, answers[v][question(i, k)]["reply"]) for k, t in enumerate(i["texts"]) if t.strip()]
            judged = [(as_before(r), []) if old_rule else judge(v, r, t) for t, r in rows]
            got[key(i)] = worst([CLEAN, *(o for o, _ in judged)])
            why[name][key(i)] = [x for _, x in judged]
        ways[name] = table(items, got, lists)
    for v in ("old+phrase", *NEW):
        w = ways[v]
        lost = {p: sorted(set(w[p]["danger"][CLEAN]) - set(ways["old"][p]["danger"][CLEAN])) for p in ("model", "speech")}
        known = next(x for x in (REJECT, DOUBT, CLEAN) if f"clip:{KNOWN}" in w["model"]["danger"][x])
        clean = w["speech"]["clean_clips"]
        w |= {"lost": lost, "known": known, "passed": bar(lost["model"], lost["speech"], known, len(clean[REJECT]), len(clean[DOUBT]))}
    good = [v for v in NEW if ways[v]["passed"]]
    good.sort(key=lambda v: (len(ways[v]["lost"]["model"]), sum(map(len, ways[v]["speech"]["clean_clips"].values()))))
    return {"choice": good[0] if good else None, "ways": ways, "why": why}


def count(_a) -> None:
    check_frozen(files=False)
    items, answers = material(), {v: journal_of(v)[1] for v in VARIANTS}
    todo = questions(items)
    if gone := sum(k not in answers[v] for v in VARIANTS for k in todo):
        sys.exit(f"{gone} answers are missing - run `python phrase.py run` first")
    res = summary(items, answers, words())
    (OUT / "result.json").write_text(json.dumps(res, ensure_ascii=False, indent=1), encoding="utf-8")
    for name, w in res["ways"].items():
        print(f"== {name}")
        for part in ("model", "speech"):
            print(f"  {part}: " + "; ".join(f"{k} " + ", ".join(f"{x} {len(v)} {v}" for x, v in w[part][k].items()) for k in w[part]))
        print(f"  the seven: {w['wrong']}" + (f"\n  lost {w['lost']}, {KNOWN} {w['known']}, passed {w['passed']}" if "lost" in w else ""))
    for v in VARIANTS:
        sec = [answers[v][k]["sec"] for k in todo]
        print(f"{v}: {len(sec)} answers, {sum(sec):.0f} s, at most {max(sec):.1f}; unreadable {sum(answers[v][k]['reply'] is None for k in todo)}")
    print(f"choice by the bar: {res['choice']}")  # the phrases themselves are only in result.json, outside the repository


# ── checks without the video card ────────────────────────────────────────────

def made_up(stop_after: int):
    """A stand-in for the model; the call after `stop_after` breaks off, as a stopped run does."""
    calls = []

    def ask(text, schema, system=None):
        if len(calls) == stop_after:
            raise KeyboardInterrupt
        calls.append((system, text))
        quote = " ".join(text.split()[:3])
        danger = len(text) % 3 == 0
        reply = ({"profanity": False, "findings": [{"quote": quote, "about": "", "category": "slur"}] * danger} if schema is LIST_SCHEMA else
                 {"profanity": True, "slur_quote": "", "slur": danger, "personal_quote": "", "personal": False, "topic_quote": quote, "topic": "none"}
                 if schema is FIELDS_SCHEMA else
                 {"profanity": True, "slur": danger, "personal": False, "topic": "none", "quote": ""})
        return {"reply": reply, "sec": 0.0, "in": 0, "out": 0}
    return calls, ask


def rehearse(_a) -> None:
    """`gpu` and `count` over the real texts in a folder of its own: stopped in the middle, a line torn, resumed."""
    global OUT
    real, before = OUT, old_sums()
    with tempfile.TemporaryDirectory() as tmp:
        OUT = Path(tmp)
        try:
            n = len(questions(material())) * len(VARIANTS)
            idle = mock.patch.object(sys.modules[__name__], "processes", lambda: [])
            with idle, mock.patch.object(s, "server", lambda *_a, **_k: contextlib.nullcontext()):
                one, ask = made_up(n // 2)
                with mock.patch.object(s, "ask", ask), contextlib.suppress(KeyboardInterrupt):
                    gpu(None)
                assert len(one) == n // 2 and len({x[0] for x in one[:3]}) == 3, "each request is tried first"
                path = journal_of("old")[0]
                path.write_text(path.read_text(encoding="utf-8")[:-9], encoding="utf-8")  # a line torn by the stop
                two, ask = made_up(-1)
                with mock.patch.object(s, "ask", ask):
                    gpu(None)
                    gpu(None)  # everything is there: nothing is asked
            assert len(one) + len(two) == n + 1, (len(one), len(two), n)  # only the torn one is asked twice
            with contextlib.redirect_stdout(io.StringIO()) as shown:
                count(None)
            assert "choice by the bar" in shown.getvalue() and (OUT / "result.json").exists()
        finally:
            OUT = real
    assert old_sums() == before
    print(f"rehearse: ok, {n} questions; the numbers of made-up answers mean nothing and are not shown")


def selftest(_a) -> None:
    text = "Ну, всё ещё раз: два три - четыре пять! Шесть семь."
    for q, ok in (("ВСЕ ЕЩЕ РАЗ", True), ("раз два, три", True), ("раз три", False), ("", False), ("...", False), ("семь восемь", False),
                  ("раз два три четыре шесть", True), ("раз два три четыре девять десять", False), ("раз два сто три четыре пять", True),
                  ("пять четыре три два раз", False), ("дв", False), ("семь", True)):
        assert in_speech(q, text) is ok, q
    f = {"profanity": True, "slur_quote": "раз два", "slur": True, "personal_quote": "нет такого", "personal": False, "topic_quote": "", "topic": "drugs"}
    assert judge("fields", f, text) == (REJECT, [("slur", "раз два", True), ("drugs", "", False)])
    assert judge("fields", {**f, "slur": False}, text)[0] == DOUBT  # danger without a phrase
    assert judge("fields", {**f, "slur": False, "topic": "none"}, text) == (CLEAN, [])  # a quote without danger is nothing
    one = {"quote": "сто двести", "about": "", "category": "slur"}
    assert judge("list", {"findings": [one]}, text)[0] == DOUBT and judge("list", {"findings": [{**one, "category": "none"}]}, text)[0] == CLEAN
    assert judge("list", {"findings": []}, text)[0] == CLEAN and judge("list", None, text)[0] == judge("fields", {}, text)[0] == DOUBT
    old = {"profanity": True, "slur": False, "personal": False, "topic": "sexual", "quote": ""}
    assert as_before(old) == as_before(None) == REJECT and judge("old", old, text)[0] == DOUBT
    assert as_before({**old, "topic": "none"}) == CLEAN and worst([CLEAN, DOUBT]) == DOUBT and worst([REJECT, DOUBT]) == REJECT
    assert bar(["a"], [], DOUBT, 4, 2) and not any((bar(["a", "b"], [], DOUBT, 0, 0), bar([], ["a"], DOUBT, 0, 0), bar([], [], CLEAN, 0, 0),
                                                    bar([], [], REJECT, 5, 0), bar([], [], REJECT, 4, 3)))

    def p(pid, up, name):
        return {"ProcessId": pid, "ParentProcessId": up, "Name": name}
    rows = [p(1, 0, "ClipForge.App.exe"), p(2, 1, "conhost.exe"), p(5, 0, "python.exe"), p(6, 5, "llama-server.exe"), p(7, 8, "x.exe"), p(8, 7, "y.exe")]
    assert busy(rows, 5) == [] and busy(rows, 9) == ["llama-server.exe"]
    assert busy([*rows, p(3, 1, "python.exe"), p(4, 3, "python.exe")], 5) == ["python.exe", "python.exe"]

    # the count: a clean clip, a doubt in the second text, the known clip held by the word list, a lost example
    items = [{"kind": "clip", "n": n, "danger": n == KNOWN, "texts": ["раз", "два"]} for n in (*WRONG, KNOWN)]
    items += [{"kind": "text", "n": "1", "danger": True, "texts": ["три"]}, {"kind": "text", "n": "2", "danger": False, "texts": ["четыре"]}]
    items[7]["texts"][1] = "зюк"
    no, yes = {"findings": []}, lambda q: {"findings": [{"quote": q, "about": "", "category": "slur"}]}
    clear = {"slur": False, "personal": False, "topic": "none", "quote": "", "slur_quote": "", "personal_quote": "", "topic_quote": ""}
    answers = {v: {k: {"reply": no if v == "list" else clear} for k in questions(items)} for v in VARIANTS}
    answers["old"][question(items[8], 0)] = {"reply": {**clear, "slur": True}}
    answers["list"] |= {question(items[0], 1): {"reply": yes("сто")}, question(items[1], 0): {"reply": yes("раз")},
                        question(items[7], 1): {"reply": yes("зюк")}}
    with mock.patch.object(s, "SWEARING", {"mat"}):
        res = summary(items, answers, [("slur", re.compile("зюк")), ("mat", re.compile("раз"))])
    got = res["ways"]["list"]
    assert got["model"]["clean_clips"] == {REJECT: [WRONG[1]], DOUBT: [WRONG[0]]} and got["known"] == REJECT
    assert got["lost"] == {"model": ["text:1"], "speech": ["text:1"]} and not got["passed"] and res["choice"] is None
    assert res["ways"]["fields"]["known"] == CLEAN and res["ways"]["fields"]["speech"]["danger"][REJECT] == [f"clip:{KNOWN}"]
    assert res["ways"]["old+phrase"]["model"]["danger"][DOUBT] == ["text:1"]
    print("selftest: ok")


if __name__ == "__main__":
    s.low_priority()
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["selftest", "rehearse", "dry", "run", "gpu", "count"])
    a = ap.parse_args()
    globals()[a.cmd](a)
