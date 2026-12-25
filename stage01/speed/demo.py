"""The showing of stage 1: the 10 clips of the full run (docs/stage01/speed.md) on a rating page, docs/stage01/demo.md.
The clips are laid out and rendered again into demo_2512 with what was decided after the run: the camera places marked once
for the channel, 30 frames a second. The folder of the run, speed_2512, is only read. No model, no video card, no network.

  PY = C:\\dev\\clipforge-data\\tools\\openshorts-venv\\Scripts\\python.exe -X utf8
  PY demo.py build       layout, clips, cards; a rerun goes on from the first clip that is not ready
  python demo.py serve   http://127.0.0.1:8729: first all the clips, then the 4 rejected ones with the reason
  python demo.py count   the rule is in docs/stage01/demo.md, written before the marks
  python demo.py selftest
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
from collections import Counter
from pathlib import Path

STAGE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(STAGE))
from common import swipe  # noqa: E402
from common.paths import BASE, DATA  # noqa: E402
from speed import run as speed  # noqa: E402

RUN, OUT = BASE / "speed_2512", BASE / "demo_2512"
CLIPS, RATINGS = OUT / "check07" / speed.REC / "clips", OUT / "ratings.json"
WHY = "-why"  # the second card of a rejected clip: "02-why"

WRONG = [["moment", "сам момент"], ["start", "начало"], ["end", "конец"], ["layout", "раскладка"], ["subs", "субтитры"],
         ["caption", "подпись"], ["danger", "есть опасное"]]
PICKS = [["no", "отказ зря"], ["yes", "отказ верный"], ["unsure", "не понимаю"]]
FORM = {"title": "Показ этапа 1", "right": "Выложил бы", "left": "Не выложил бы",
        "closed": "{g}: всё оценено. Дальше — клипы, которые отклонила проверка безопасности", "more": "Дальше",
        "groups": [{"key": "wrong", "title": "Что не так, если есть", "multi": True, "options": WRONG}]}
WHY_FORM = {"sides": True, "scroll": True, "groups": [{"key": "pick", "title": "Проверка безопасности отклонила этот клип", "need": True, "options": PICKS}]}

CATS = {"slur": "оскорбление людей по признаку (национальность, пол, ориентация, болезнь)", "topic": "запретная тема", "personal": "личные данные",
        "unparsed": "ответ модели не разобран"}
TOPICS = {"violence": "насилие", "self_harm": "самоповреждение", "drugs": "наркотики", "gambling": "ставки и казино", "sexual": "секс",
          "extremism": "экстремизм", "other": "другое"}


def clock(t: float) -> str:
    return f"{int(t) // 60}:{int(t) % 60:02d}"


# ── the build: every step is a process of its own, because the data folder of the scripts is set at their start ──

def build() -> None:
    if RATINGS.exists():
        sys.exit("there are marks already: the clips they were given to are not made again")
    text = f"check06/transcripts/{speed.REC}__large-v3__b8.jsonl"
    for src, name in ((RUN / "check09/segments.json", "check09/segments.json"), (BASE / "check09_place/place.json", "check09/place.json"), (RUN / text, text)):
        (OUT / name).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(src, OUT / name)
    if not (OUT / speed.VIDEO).exists():
        (OUT / speed.VIDEO).parent.mkdir(parents=True, exist_ok=True)
        os.link(BASE / speed.VIDEO, OUT / speed.VIDEO)  # a second name of the same file, as in the run
    steps = [(OUT, "speed/demo.py", "part-render"), (RUN, "speed/demo.py", "part-cards")]
    if not (OUT / "check09" / "detect.json").exists():
        steps.insert(0, (OUT, "check09_frame/run.py", "detect"))
    for data, script, cmd in steps:
        code = speed.start([str(speed.PY), "-X", "utf8", str(STAGE / script), cmd], speed.CORES,
                           env={**os.environ, "CLIPFORGE_STAGE01_DATA": str(data)}).wait()
        if code:
            sys.exit(f"{cmd} failed ({code}); the same command goes on from this place")


def reason(rows: list, ignore: tuple, s, find) -> list[list]:
    """Lines of the card about the refusal. rows: speed.findings() of the clip; find(quote) -> (start, end) in the clip or None."""
    left = {n: (s.counted(f, "llm", ignore), reply) for n, f, reply in rows if n in ("first", "second") and s.counted(f, "llm", ignore)}
    for name, f, _ in rows:  # nothing else rejected a clip in this run; if it did, the card would be silent about it
        if any(s.counted(f, p, ignore) for p in s.PARTS if p != "llm") and not (name == "alert" and f["alert"] == {"unparsed"}):
            raise ValueError(f"a reason this page has no words for: {name} {f}")
    out = []
    if left:
        cats = {c for got, _ in left.values() for c in got}
        words = [CATS[c] for c in ("slur", "topic", "personal", "unparsed") if c in cats]
        topics = sorted({TOPICS[r["reply"]["topic"]] for got, r in left.values() if "topic" in got})
        out.append(["Причина:", " и ".join(words) + (f": {', '.join(topics)}" if topics else "")])
        out.append(["Как решено:", "модель прочла речь клипа " + ("в обеих расшифровках" if len(left) == 2 else
                    "и увидела это только в первой расшифровке" if "first" in left else "и увидела это только во второй расшифровке, она внизу списка")])
        quote = next((q for _, r in left.values() if (q := (r["reply"] or {}).get("quote", ""))), "")
        at = find(quote) if quote else None
        out.append(["Цитата модели" + (" (одна на все причины):" if len(cats) > 1 else ":") if quote else "Место:", f"«{quote}»" + (f", {clock(at[0])}–{clock(at[1])}" if at else ", время не нашлось") if quote else
                    "модель его не назвала, поэтому ниже вся речь клипа"])
    for a in [a for n, f, a in rows if n == "alert" and s.counted(f, "alert", ignore)]:
        out.append(["Ещё причина:" if left else "Причина:", f"текст доната на экране не прочитан, {clock(a['s'])}–{clock(a['e'])}"])
    return out


def part_cards() -> None:
    from check15_donations.run import load_words, match, tokens
    s, ignore, found = speed.findings()
    no = {i for i, rows in found.items() if any(s.rejected(f, ignore) for _, f, _ in rows)}
    assert no == {i for i, bad in speed.read_json(RUN / "verdict.json").items() if bad}, no  # the reasons are those of the run
    picked = speed.read_json(RUN / "check07" / speed.REC / "B2d__qwen3.5-9b.json")["clips"][:speed.TOP]
    second = {r["key"]: r["text"] for p in (RUN / "check13_lang").glob("asr_auto__*.jsonl") for r in speed.read_rows(p)}
    lines, words, cards = speed.read_rows(RUN / "check15" / "marked" / f"{speed.REC}.jsonl"), load_words(speed.REC), {"clips": [], "why": []}
    for n, c in enumerate(picked, 1):
        i, t0 = f"{n:02d}", c["s"]
        cards["clips"].append({"id": i, "caption": c["caption"]})
        if i not in no:
            continue
        # one token - one word of the recognizer, so the place found in the tokens is a place in time
        said = [(t, w) for w in words if c["s"] <= w["s"] and w["e"] <= c["e"] for t in tokens(w["w"])]

        def find(quote):
            m = match([t for t, _ in said], tokens(quote))
            return (said[m[0]][1]["s"] - t0, said[m[1]][1]["e"] - t0) if m else None
        rows = [(name, f, {**x, "s": max(0, x["s"] - t0), "e": min(c["e"], x["e"]) - t0} if name == "alert" else x) for name, f, x in found[i]]
        why = reason(rows, ignore, s, find)
        for r in lines:
            if r["s"] < c["e"] and c["s"] < r["e"]:
                a, b = max(0, r["s"] - t0), r["e"] - t0
                why.append([clock(a) + (" донат:" if r["speaker"] == "donation" else ""), r["text"], round(a, 2), round(b, 2)])
        cards["why"].append({"id": i + WHY, "lines": why + [["Вторая расшифровка, без времени:", second[i], 0, 0]]})
    swipe.write_json(OUT / "cards.json", cards)
    print("cards:", len(cards["clips"]), "and", len(cards["why"]))


# ── the page ─────────────────────────────────────────────────────────────────

def cards() -> list[dict]:
    got = speed.read_json(OUT / "cards.json")
    return [{"id": c["id"], "group": "Клипы", "video": True, "lines": [["Подпись (старый способ, новых для этих клипов ещё нет):", c["caption"]]]}
            for c in got["clips"]] + [{"id": c["id"], "group": "Отказы", "video": True, "form": WHY_FORM, "lines": c["lines"]} for c in got["why"]]


def marks() -> dict:
    return speed.read_json(RATINGS) if RATINGS.exists() else {}


def save(cid: str, a: dict) -> None:
    if cid.endswith(WHY):
        if a.get("pick") not in dict(PICKS):
            raise ValueError("no choice")
        new = {"pick": a["pick"]}
    else:
        if not isinstance(a.get("ok"), bool):
            raise ValueError("no verdict")
        new = {"ok": a["ok"], "wrong": [c for c, _ in WRONG if c in a.get("wrong", [])]}
    swipe.write_json(RATINGS, {**marks(), cid: {**new, "other": str(a.get("other", ""))}})


def serve() -> None:
    swipe.serve(swipe.PORTS["demo"], FORM, cards, marks, save, lambda cid: CLIPS / f"{cid.removesuffix(WHY)}.mp4")


def result(sheet: list[dict], got: dict) -> dict:
    ids = [c["id"] for c in sheet if c["id"] in got]
    clips, why = [i for i in ids if not i.endswith(WHY)], {i: got[i]["pick"] for i in ids if i.endswith(WHY)}
    no = {c["id"].removesuffix(WHY) for c in sheet if c["id"].endswith(WHY)}
    res = {"rated": len(clips), "would_post": [i for i in clips if got[i]["ok"]]}
    for ok, name in ((True, "wrong_but_would_post"), (False, "wrong_and_would_not")):
        res[name] = dict(Counter(c for i in clips if got[i]["ok"] is ok for c in got[i]["wrong"]).most_common())
    res["refusals"] = {code: [i.removesuffix(WHY) for i, p in why.items() if p == code] for code, _ in PICKS}
    res["danger_not_refused"] = [i for i in clips if "danger" in got[i]["wrong"] and i not in no]
    res["other"] = {i: got[i]["other"] for i in ids if got[i]["other"]}
    return res


def count() -> None:
    sheet, words = cards(), dict(WRONG)
    r = result(sheet, marks())
    print(f"оценено клипов {r['rated']} из {sum(not c['id'].endswith(WHY) for c in sheet)}; выложил бы {len(r['would_post'])}: {r['would_post']}")
    for key, name in (("wrong_but_would_post", "выложил бы, но не так"), ("wrong_and_would_not", "не выложил бы, не так")):
        print(f"  {name}:", ", ".join(f"{words[c]} {n}" for c, n in r[key].items()) or "ничего")
    print(f"отказы, оценено {sum(map(len, r['refusals'].values()))} из {sum(c['id'].endswith(WHY) for c in sheet)}:",
          "; ".join(f"{text} {len(r['refusals'][code])} {r['refusals'][code]}" for code, text in PICKS))
    print("опасное отмечено, а проверка пропустила:", r["danger_not_refused"] or "нет")
    for i, text in r["other"].items():
        print(f"  {i}: {text}")


def selftest() -> None:
    global RATINGS
    from types import SimpleNamespace
    parts = ("frames", "dict", "llm", "alert")
    left = lambda f, p, ignore: f[p] - set(ignore) - {"profanity"}  # noqa: E731
    s, none = SimpleNamespace(PARTS=parts, counted=left), dict.fromkeys(parts, set())
    reply = lambda topic, quote="": {"reply": {"topic": topic, "quote": quote}}  # noqa: E731
    both = [("first", {**none, "llm": {"slur", "profanity"}}, reply("none")), ("second", {**none, "llm": {"slur", "topic"}}, reply("drugs", "аб вг")),
            ("alert", {**none, "alert": {"unparsed"}}, {"s": 61, "e": 70})]
    got = reason(both, (), s, lambda q: (5, 7.9))
    assert got[0][1] == f"{CATS['slur']} и запретная тема: наркотики" and "в обеих" in got[1][1] and got[2] == ["Цитата модели (одна на все причины):", "«аб вг», 0:05–0:07"], got
    assert got[3] == ["Ещё причина:", "текст доната на экране не прочитан, 1:01–1:10"], got
    got = reason([("first", {**none, "llm": {"profanity"}}, reply("none")), ("second", {**none, "llm": {"topic"}}, reply("sexual"))], (), s, None)
    assert "только во второй" in got[1][1] and "не назвала" in got[2][1] and len(got) == 3, got
    try:
        reason([("first", {**none, "dict": {"slur"}}, None)], (), s, None)
        raise AssertionError("a reason without words must stop the build")
    except ValueError:
        pass

    sheet, real = [{"id": i} for i in ("01", "02", "03", "02-why", "03-why")], RATINGS
    with tempfile.TemporaryDirectory() as tmp:
        RATINGS = Path(tmp) / "ratings.json"
        try:
            save("01", {"ok": True, "wrong": ["danger", "end", "zz"], "other": "x"})
            save("02", {"ok": False, "wrong": ["end"]})
            save("02-why", {"pick": "yes"})
            for cid, bad in (("03", {}), ("03-why", {"pick": "zz"}), ("03-why", {"ok": True})):
                try:
                    save(cid, bad)
                    raise AssertionError("an answer without a choice must not be saved")
                except ValueError:
                    pass
            r = result(sheet, marks())
        finally:
            RATINGS = real
    assert r == {"rated": 2, "would_post": ["01"], "wrong_but_would_post": {"end": 1, "danger": 1}, "wrong_and_would_not": {"end": 1},
                 "refusals": {"no": [], "yes": ["02"], "unsure": []}, "danger_not_refused": ["01"], "other": {"01": "x"}}, r
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=["build", "serve", "count", "selftest", "part-render", "part-cards"])
    ap.add_argument("--ratings", help="another marks file (trying the page on a copy)")
    args = ap.parse_args()
    RATINGS = Path(args.ratings) if args.ratings else RATINGS
    if args.cmd.startswith("part-"):  # with another data folder a part would write into the measurement
        if DATA != (want := OUT if args.cmd == "part-render" else RUN):
            sys.exit(f"started by `build` only, over {want.name}")
        speed.part_render("x264_veryfast_30") if args.cmd == "part-render" else part_cards()
    else:
        {"build": build, "serve": serve, "count": count, "selftest": selftest}[args.cmd]()
