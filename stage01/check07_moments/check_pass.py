"""Check 7, the third pass: a local model rereads a chosen clip with the lines around it and says whether the
thought is finished, whether it is clear without context, whether it is boring, where the borders should be and
whether to keep the clip. A measurement on the 40 clips the user has rated; it selects nothing new.

  python check_pass.py selftest                                   no model needed
  python check_pass.py run --model qwen3.5-9b --variant v1 --recs К1-З2 К1-З3    a rerun continues where it stopped
  python check_pass.py score                                      every run against the user's ratings
  --src: the folder with sheet.json and ratings.json (read only), --out: the folder for journals and results

"run" reads only the borders of a clip from sheet.json: the model never sees the ratings, the tags, the notes,
nor the score, caption and reason of pass 2. Only "score" opens ratings.json.
"""
import argparse
import json
import time
import zlib
from pathlib import Path

import run as r

SRC = r.DATA / "check07" / "trial_2312_marked"
OUT = r.DATA / "check07" / "check_pass_2412"
TUNE, CONTROL = ("К1-З2", "К1-З3"), ("К1-З4", "К1-З1")  # prompts are tuned on the first pair only
SHORT = 40  # seconds, the baseline "reject what is shorter"
PAUSE = 1  # seconds, the baseline "the end is cut if speech goes on sooner than this"
MOVED = 0.5  # seconds, a smaller shift of a border is not a shift

RULES = """
Ответь только JSON, поля по порядку:
- about — что происходит в клипе, одно короткое предложение;
- after — что происходит в строках сразу после конца клипа, одно короткое предложение;
- ended — true, если к последней строке клипа мысль, история или шутка закончена; false, если она обрывается;
- clear — true, если клип поймёт случайный зритель, который видит только сам клип; false, если нужны строки \
вокруг, карточка канала или знание стрима;
- boring — true, если в клипе ничего не происходит: нет истории, шутки, эмоции, спора или мнения;
- change — true, если границы надо сдвинуть; false — границы не менять;
- first, last — номера первой и последней строки клипа: новые, а если границы не меняются — нынешние;
- keep — true — оставить клип (с новыми границами, если они сдвинуты), false — забраковать."""

V1 = """Ты проверяешь готовый клип из записи стрима перед показом случайному зрителю, который не знает стримера \
и не видел стрим.
Тебе дают расшифровку речи: строки до клипа, сам клип между отметками «НАЧАЛО КЛИПА» и «КОНЕЦ КЛИПА» и строки \
после него. В начале каждой строки — её номер и [начало–конец] в секундах. Расшифровка автоматическая и может \
содержать ошибки, особенно в именах. Карточка канала помогает тебе понять, о чём речь; у зрителя её нет.
Проверь конец: прочитай строки после клипа. Если в них продолжается та же мысль, история или шутка — клип \
обрезан: сдвинь конец до строки, где она завершается. Если после развязки в клип попало лишнее — сдвинь конец \
раньше. Клип с новыми границами — от 20 секунд до 3 минут.
Забракуй клип, если его не спасти сдвигом границ: он непонятен без контекста или в нём ничего не происходит."""

# v2, after v1 called nearly every end unfinished because the talk goes on: the same topic going on is no cut
V2 = """Ты проверяешь готовый клип из записи стрима перед показом случайному зрителю, который не знает стримера \
и не видел стрим.
Тебе дают расшифровку речи: строки до клипа, сам клип между отметками «НАЧАЛО КЛИПА» и «КОНЕЦ КЛИПА» и строки \
после него. В начале каждой строки — её номер и [начало–конец] в секундах. Расшифровка автоматическая и может \
содержать ошибки, особенно в именах. Карточка канала помогает тебе понять, о чём речь; у зрителя её нет.
Проверь конец. Стример говорит без остановки, поэтому после клипа почти всегда что-то следует, часто на ту же \
тему, — это не обрыв. Обрыв — когда в самом клипе начато и не доведено: фраза не договорена, на заданный вопрос \
нет ответа, у истории нет исхода, у шутки нет развязки или реакции, а в ближайших строках после клипа это есть. \
Пример обрыва: клип кончается на «и тут открывается дверь, а там…», а кто был за дверью — в следующей строке. \
Пример законченного: рассказ о соседе кончился смехом, а дальше стример вспоминает другого соседа.
Если это обрыв — сдвинь конец до строки, где начатое завершается: обычно это несколько строк, а не минуты. Если \
нет — границы не меняй.
Проверь понятность: перечисли про себя, о ком и о чём речь в клипе. Если без строк до клипа не понять, о чём \
говорят или над чем смеются, — клип непонятен. Незнакомое имя само по себе не мешает.
Забракуй клип, если сдвиг границ его не спасёт: суть непонятна без контекста или в клипе ничего не происходит."""
RULES2 = RULES.replace("- after — что происходит в строках сразу после конца клипа, одно короткое предложение;",
                       "- after — что именно в клипе начато и не доведено и в какой строке оно завершается; если ничего — «ничего»;")
# v3, after v2 objected to almost nothing: compare the nearest lines with the last ones; doubts are named first
V3 = """Ты строгий редактор: проверяешь готовый клип из записи стрима перед показом случайному зрителю, который \
не знает стримера и не видел стрим.
Тебе дают расшифровку речи: строки до клипа, сам клип между отметками «НАЧАЛО КЛИПА» и «КОНЕЦ КЛИПА» и строки \
после него. В начале каждой строки — её номер и [начало–конец] в секундах. Расшифровка автоматическая и может \
содержать ошибки, особенно в именах. Карточка канала помогает тебе понять, о чём речь; у зрителя её нет.
Конец. Сравни последние три строки клипа с первыми пятью строками после него:
- эти пять строк договаривают ту же фразу, досказывают тот же случай, отвечают на тот же вопрос или в них \
звучат развязка, итог или реакция на сказанное — клип обрезан; сдвинь конец до строки, где это завершается, \
обычно это от 5 до 30 секунд;
- в них новый случай, новый вопрос, новый донат, другая тема или только повторы и общие рассуждения — клип \
закончен, границы не меняй.
Понятность. Представь, что человек видит только клип. Назови, чего он не поймёт: о каком событии, человеке или \
предмете речь, на что реагирует стример, почему это смешно или важно. Если без этого пропадает суть клипа — \
клип непонятен. Если суть ясна, а неизвестна лишь мелочь или имя — понятен.
Забракуй клип, если он непонятен или скучен и новые границы этого не исправят."""
RULES3 = RULES.replace("- after — что происходит в строках сразу после конца клипа, одно короткое предложение;",
                       "- after — что в первых пяти строках после клипа: завершение того же или новое, и чего не поймёт \
зритель, видящий только клип; два коротких предложения;")
VARIANTS = {"v1": V1 + RULES, "v2": V2 + RULES2, "v3": V3 + RULES3}

_BOOL, _INT = {"type": "boolean"}, {"type": "integer"}
SCHEMA = {"type": "object", "properties": {"about": r._STR, "after": r._STR, "ended": _BOOL, "clear": _BOOL,
                                           "boring": _BOOL, "change": _BOOL, "first": _INT, "last": _INT,
                                           "keep": _BOOL}}
SCHEMA["required"] = list(SCHEMA["properties"])


def show(segs: list[dict], clip: dict) -> tuple[str, list[dict]]:
    """The numbered lines around a clip, the clip between marks, and the same lines as data (line N is item N-1).
    The context is that of pass 2: CONTEXT_PAD before, CONTEXT_AFTER after."""
    lo, hi = clip["s"] - r.CONTEXT_PAD, clip["e"] + r.CONTEXT_AFTER
    shown = [g for g in segs if lo <= g["s"] < hi]
    out = []
    for n, (g, text) in enumerate(zip(shown, r.lines(shown, lo, hi, True).split("\n"), strict=True), 1):
        if abs(g["s"] - clip["s"]) < 0.02 and "=== НАЧАЛО КЛИПА ===" not in out:
            out.append("=== НАЧАЛО КЛИПА ===")
        out.append(f"{n}. {text}")
        if abs(g["e"] - clip["e"]) < 0.02 and "=== КОНЕЦ КЛИПА ===" not in out:
            out.append("=== КОНЕЦ КЛИПА ===")
    if sum(x.startswith("===") for x in out) != 2:
        raise ValueError("the borders of the clip are not borders of transcript lines")
    return "\n".join(out), shown


def verdict(reply: str, clip: dict, shown: list[dict]) -> dict | None:
    """A reply -> flags and borders; None if it does not follow the schema. Impossible borders (no such line, the
    first after the last, shorter than MIN_LEN) leave the clip as it was and are marked "bad"; a clip longer than
    MAX_LEN is shortened to a line border by "fit" and marked "cut"."""
    v = r.parse_json(reply)
    if v is None or any(type(v.get(k)) is not (bool if t == _BOOL else int)
                        for k, t in SCHEMA["properties"].items() if t in (_BOOL, _INT)):
        return None
    out = {k: v[k] for k in ("ended", "clear", "boring", "keep")} | {"s": clip["s"], "e": clip["e"], "bad": False, "cut": False}
    if v["change"]:
        a, b = v["first"], v["last"]
        new = (r.fit({"s": shown[a - 1]["s"], "e": shown[b - 1]["e"]}, shown[a - 1:b], float("-inf"), float("inf"))
               if 1 <= a <= b <= len(shown) else None)
        out |= ({"s": new["s"], "e": new["e"], "cut": shown[b - 1]["e"] - shown[a - 1]["s"] > r.MAX_LEN}
                if new else {"bad": True})
    return out


def truth(mark: dict) -> dict:
    """The user's rating as answers to the same questions; None - the question about the borders was skipped."""
    b = mark.get("bounds")
    return {"end": None if b is None else "end" in b, "context": "context" in mark["tags"],
            "boring": "boring" in mark["tags"], "reject": not mark["ok"]}


def tally(said: list[bool], true: list) -> dict:
    """Caught of the real ones, false alarms of the rest; clips without an answer of the user are out."""
    pairs = [(s, t) for s, t in zip(said, true, strict=True) if t is not None]
    return {"caught": sum(s and t for s, t in pairs), "of": sum(t for _, t in pairs),
            "false": sum(s and not t for s, t in pairs), "of_rest": sum(not t for _, t in pairs)}


def compare(clips: list[dict], marks: dict, got: dict) -> dict:
    """Clips with "gap" (seconds of silence after the end), the user's marks and the verdicts by clip id."""
    true = [truth(marks[c["id"]]) for c in clips]
    empty = {"ended": True, "clear": True, "boring": False, "keep": True, "bad": False, "cut": False}  # no verdict = no objection
    v = [got[c["id"]] or empty | {"s": c["s"], "e": c["e"]} for c in clips]
    said = {"end": [not x["ended"] for x in v], "context": [not x["clear"] for x in v],
            "boring": [x["boring"] for x in v], "reject": [not x["keep"] for x in v]}
    short = [c["e"] - c["s"] < SHORT for c in clips]
    shift = [(marks[c["id"]].get("bounds") or [], round(x["e"] - c["e"], 1)) for c, x in zip(clips, v)]
    model = {k: tally(said[k], [t[k] for t in true]) for k in said}
    e, j = model["end"], model["reject"]
    kept = [not t["reject"] for t, x in zip(true, v) if x["keep"]]
    return {"clips": len(clips), "unparsed": sum(got[c["id"]] is None for c in clips), "bad_borders": sum(x["bad"] for x in v),
            "shortened": sum(x["cut"] for x in v),
            "model": model, "short": {k: tally(short, [t[k] for t in true]) for k in said},
            "pause": tally([c["gap"] < PAUSE for c in clips], [t["end"] for t in true]),
            "kept_good": [sum(kept), len(kept)],
            "end_shift_cut": [d for b, d in shift if "end" in b],
            "end_shift_late": [d for b, d in shift if "end_late" in b],
            "end_shift_ok": [d for b, d in shift if "ok" in b],
            "end_moved_ok": sum(abs(d) > MOVED for b, d in shift if "ok" in b),
            # the working bar: half of the cut ends caught, at most a quarter of the good clips rejected
            "bar": e["caught"] * 2 >= e["of"] and j["false"] * 4 <= j["of_rest"]}


def load(rec: str) -> list[dict]:
    return r.relines(r.read_words(r.transcript(rec, None), 0, r.DATA / "check15" / "marked" / f"{rec}.jsonl"))


def sheet(src: Path, recs) -> list[dict]:
    rows = json.loads((src / "sheet.json").read_text(encoding="utf-8"))
    return [{k: c[k] for k in ("id", "rec", "s", "e")} for c in rows if c["rec"] in recs]  # nothing of pass 2 but the borders


def left(rows: list[dict], key: dict) -> list[str]:
    """Clips still to ask: a rerun skips the answered ones and refuses a journal made with another prompt."""
    done = {x["id"]: x["key"] for x in rows}
    if any(done[i] != key[i] for i in done.keys() & key.keys()):
        raise SystemExit("the journal was made with another prompt: give the changed prompt a new variant name")
    return [i for i in key if i not in done]


def run(a) -> None:
    system, card = VARIANTS[a.variant] + r.DONATION, r.card_top(r.CARD)
    segs = {rec: load(rec) for rec in a.recs}
    asks = {c["id"]: (c, r.pass2_user(card, show(segs[c["rec"]], c)[0])) for c in sheet(a.src, a.recs)}
    a.out.mkdir(parents=True, exist_ok=True)
    journal = a.out / f"{a.variant}__{a.model}.calls.jsonl"
    key = {i: zlib.crc32((system + user).encode()) for i, (_, user) in asks.items()}
    todo = left(r.read_journal(journal), key)
    if not todo:
        print("done before, nothing to ask")
        return
    r.OUT, r.PARALLEL = a.out, 1  # the server log goes to our folder; one slot: less memory, no batching between calls
    base = r.gpu_mib()
    server, load_s = r.start_server(a.model, 99)
    try:
        t0 = time.time()
        for i in todo:
            t = time.time()
            reply, use = r.ask(system, asks[i][1], SCHEMA, 700)
            with open(journal, "a", encoding="utf-8") as f:
                f.write(json.dumps({"id": i, "rec": asks[i][0]["rec"], "key": key[i], "reply": reply,
                                    "in": use.get("prompt_tokens", 0), "out": use.get("completion_tokens", 0),
                                    "sec": round(time.time() - t, 2)}, ensure_ascii=False) + "\n")
        stats = {"model": a.model, "variant": a.variant, "recs": a.recs, "asked": len(todo), "load_s": round(load_s, 1),
                 "calls_s": round(time.time() - t0, 1), "gpu_base_mib": base, "gpu_peak_mib": r.gpu_mib(),
                 "when": time.strftime("%Y-%m-%d %H:%M:%S")}
    finally:
        server.terminate()
        server.wait()
    # shortcut: after a crash only the rerun gets a row here; the seconds of every call are in the journal
    with open(a.out / "runs.jsonl", "a", encoding="utf-8") as f:
        f.write(json.dumps(stats, ensure_ascii=False) + "\n")
    print(json.dumps(stats, ensure_ascii=False))


def score(a) -> None:
    marks = json.loads((a.src / "ratings.json").read_text(encoding="utf-8"))
    segs = {rec: load(rec) for rec in TUNE + CONTROL}
    result = {}
    for journal in sorted(a.out.glob("*.calls.jsonl")):
        replies = {x["id"]: x["reply"] for x in r.read_journal(journal)}
        for name, recs in (("tune", TUNE), ("control", CONTROL)):
            clips = sheet(a.src, recs)
            if not replies.keys() >= {c["id"] for c in clips}:
                continue  # not run, or not finished
            got = {}
            for c in clips:
                after = [g["s"] for g in segs[c["rec"]] if g["s"] >= c["e"] - 0.02]
                c["gap"] = min(after, default=float("inf")) - c["e"]
                got[c["id"]] = verdict(replies[c["id"]], c, show(segs[c["rec"]], c)[1])
            result[f"{journal.name.split('.calls')[0]} {name}"] = res = compare(clips, marks, got)
            print(journal.name.split(".calls")[0], name, json.dumps(res, ensure_ascii=False))
    (a.out / "score.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")


def selftest(_a) -> None:
    segs = [{"s": t + 0.0, "e": t + 9.004, "text": f"строка {t}", "speaker": "donation" if t == 100 else None}
            for t in range(0, 400, 10)]
    clip = {"id": "a", "rec": "x", "s": 100.0, "e": 129.0}
    text, shown = show(segs, clip)
    rows = text.split("\n")
    assert len(shown) == 21 and rows[0] == "1. [40–49] строка 40" and shown[-1]["s"] == 240, (len(shown), rows[0])
    assert rows[6:12] == ["=== НАЧАЛО КЛИПА ===", f"7. [100–109] {r.DONATION_LABEL}строка 100", "8. [110–119] строка 110",
                          "9. [120–129] строка 120", "=== КОНЕЦ КЛИПА ===", "10. [130–139] строка 130"], rows[6:12]
    try:
        show(segs, {**clip, "e": 125.0})
        raise AssertionError("a border inside a line must not pass")
    except ValueError:
        pass
    full = {"about": "", "after": "", "ended": False, "clear": True, "boring": False, "change": True,
            "first": 7, "last": 11, "keep": True}
    say = lambda **k: verdict(json.dumps({**full, **k}), clip, shown)  # noqa: E731
    assert (say()["s"], say()["e"], say()["ended"], say()["bad"]) == (100.0, 149.0, False, False), say()
    assert say(change=False, last=99)["e"] == 129.0 and not say(change=False, last=99)["bad"]
    for bad in ({"last": 22}, {"first": 0}, {"first": 12}, {"last": 7}):  # no such line, reversed, shorter than 20 s
        assert say(**bad)["bad"] and say(**bad)["e"] == 129.0, bad
    assert say(first=1, last=21)["e"] - 40 <= r.MAX_LEN and not say(first=1, last=21)["bad"]
    assert say(first=1, last=21)["cut"] and not say()["cut"]  # too long: cut at a line
    assert say(ended="нет") is None and say(first=True) is None and verdict("не JSON", clip, shown) is None
    assert left([{"id": "a", "key": 1}], {"a": 1, "b": 2}) == ["b"] and left([], {"a": 1}) == ["a"]
    try:
        left([{"id": "a", "key": 9}], {"a": 1})
        raise AssertionError("a journal of another prompt must be refused")
    except SystemExit:
        pass
    assert tally([True, True, False, True], [True, False, True, None]) == {"caught": 1, "of": 2, "false": 1, "of_rest": 1}
    marks = {"a": {"ok": False, "tags": ["context"], "bounds": ["end"]}, "b": {"ok": True, "tags": [], "bounds": ["ok"]},
             "c": {"ok": True, "tags": ["story"]}}
    clips = [{**clip, "id": i, "gap": g} for i, g in (("a", 0.2), ("b", 5), ("c", 0.1))]
    res = compare(clips, marks, {"a": say(keep=False), "b": say(ended=True, change=False), "c": None})
    assert res["model"]["end"] == {"caught": 1, "of": 1, "false": 0, "of_rest": 1} == res["pause"], res
    assert res["model"]["reject"] == {"caught": 1, "of": 1, "false": 0, "of_rest": 2} and res["kept_good"] == [2, 2], res
    assert res["short"]["reject"]["false"] == 2 and res["unparsed"] == 1 and res["bar"], res
    assert res["end_shift_cut"] == [20.0] and res["end_shift_ok"] == [0.0] and res["end_moved_ok"] == 0, res
    assert not compare(clips, marks, {"a": say(), "b": say(keep=False), "c": None})["bar"]  # 1 of 2 good ones rejected
    assert not compare(clips, marks, {"a": say(ended=True), "b": None, "c": None})["bar"]  # the cut end is missed
    assert len({RULES, RULES2, RULES3}) == 3  # the replaced line of the rules is still there
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--src", type=Path, default=SRC)
    ap.add_argument("--out", type=Path, default=OUT)
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("selftest").set_defaults(fn=selftest)
    sub.add_parser("score").set_defaults(fn=score)
    p = sub.add_parser("run")
    p.add_argument("--model", required=True, choices=r.MODELS)
    p.add_argument("--variant", required=True, choices=VARIANTS)
    p.add_argument("--recs", nargs="+", required=True, choices=TUNE + CONTROL)
    p.set_defaults(fn=run)
    args = ap.parse_args()
    r.low_priority()
    args.fn(args)
