"""Check 7: the ratings of run B and a trial of tuning the clip score on the user's ratings (docs/CONCEPT.md, section 4).

  python tune.py selftest          no model, no data needed
  python tune.py part1             "good" of runs A2d and B2d and what the user marked
  python tune.py ask               way "b": Qwen3.5 9B with rated examples scores every clip; a rerun continues
  python tune.py score             ways "a" and "b" against the score of pass 2, leaving one recording out

Way "a": a logistic regression over what the application knows without the user (FEATURES). Way "b": rated clips of
the OTHER recordings as examples in the prompt. The tags, borders and notes of the user are never an input.
Reads check07/chat_2412 and the older check07/sheet.json, writes to check07/score_tuning_2412.
"""
import argparse
import json
import math
import random
import time
import zlib
from itertools import accumulate
from pathlib import Path

import check_pass as cp
import run as r

SRC, OLD = r.DATA / "check07" / "chat_2412", r.DATA / "check07"
OUT = r.DATA / "check07" / "score_tuning_2412"
RECS = ("К1-З1", "К1-З4", "К1-З3", "К1-З2")
FEATURES = ("score", "window", "length", "chat_speed", "chat_peak", "chat_laugh", "donation", "tempo", "pauses", "gap")
LAMBDA = 10  # L2 on standardised features; set before the count, not tuned
TOP = 4  # the default daily limit of an account
MIN_BAD = 3  # fewer bad clips in a recording: its AUC is not read and not averaged
EXAMPLES = 6  # accepted and as many rejected clips in the prompt
SEED, DRAWS, REFITS, CURVE = 1, 10000, 1000, 200

SYSTEM = """Ты помогаешь одному человеку отбирать короткие вертикальные клипы из записей стримов. Он смотрит готовый \
клип и говорит «принят» или «отклонён».
Сначала тебе дают расшифровки клипов, которые он уже посмотрел, с его решением. Пойми по ним, что он принимает, \
а что отклоняет. Потом дают новый клип. В начале каждой строки — [начало–конец] в секундах от начала записи. \
Расшифровка сделана автоматически и может содержать ошибки, особенно в именах. Карточка канала помогает понять, \
о чём речь.
Оцени новый клип числом от 0 до 100: насколько вероятно, что этот человек его примет. 0 — точно отклонит, 100 — \
точно примет. Используй всю шкалу: клипы надо расставить по порядку, одинаковые оценки этому мешают.
Ответь только JSON: {"score": число, "reason": "одно короткое предложение"}""" + r.DONATION


# ── counting: pure functions, covered by selftest ────────────────────────────

def auc(values: list[float], ok: list[bool]) -> float | None:
    """Chance that a good clip stands above a bad one, a tie is a half; None without both kinds."""
    good, bad = [v for v, k in zip(values, ok) if k], [v for v, k in zip(values, ok) if not k]
    if not good or not bad:
        return None
    return sum((g > b) + (g == b) / 2 for g in good for b in bad) / len(good) / len(bad)


def top(values: list[float], ok: list[bool], n: int = TOP) -> float:
    """Good clips among the n best; clips tied at the edge share the places left (the mean over a random order)."""
    edge = sorted(values, reverse=True)[n - 1]
    above = [k for v, k in zip(values, ok) if v > edge]
    tied = [k for v, k in zip(values, ok) if v == edge]
    return sum(above) + (n - len(above)) * sum(tied) / len(tied)


def fisher(a: int, n: int, b: int, m: int) -> float:
    """Two-sided exact test of a of n against b of m."""
    p = [math.comb(n, i) * math.comb(m, a + b - i) if 0 <= a + b - i <= m else 0 for i in range(n + 1)]
    return sum(x for x in p if x <= p[a]) / sum(p)


def solve(a: list[list[float]], b: list[float]) -> list[float]:
    """Gaussian elimination without pivoting: the matrix here is symmetric and positive definite."""
    a, n = [[*row, y] for row, y in zip(a, b)], len(b)
    for i in range(n):
        for j in range(i + 1, n):
            f = a[j][i] / a[i][i]
            for k in range(i, n + 1):
                a[j][k] -= f * a[i][k]
    x = [0.0] * n
    for i in reversed(range(n)):
        x[i] = (a[i][n] - sum(a[i][k] * x[k] for k in range(i + 1, n))) / a[i][i]
    return x


def fit(rows: list[list[float]], ok: list[bool], lam: float = LAMBDA):
    """Logistic regression with L2, Newton's steps. Returns (score of a row, weights of the standardised features)."""
    n, cols = len(rows), list(zip(*rows))
    mean = [sum(c) / n for c in cols]
    sd = [math.sqrt(sum((v - m) ** 2 for v in c) / n) or 1.0 for c, m in zip(cols, mean)]
    x = [[1.0, *((v - m) / s for v, m, s in zip(row, mean, sd))] for row in rows]
    d = len(mean) + 1
    w, reg = [0.0] * d, [1e-3] + [lam] * (d - 1)  # the constant is almost free
    for _ in range(25):
        p = [1 / (1 + math.exp(-max(-30.0, min(30.0, sum(a * b for a, b in zip(w, row)))))) for row in x]
        grad = [sum((q - k) * row[i] for q, k, row in zip(p, ok, x)) + reg[i] * w[i] for i in range(d)]
        hess = [[sum(q * (1 - q) * row[i] * row[j] for q, row in zip(p, x)) + (reg[i] if i == j else 0)
                 for j in range(d)] for i in range(d)]
        step = solve(hess, grad)
        w = [a - b for a, b in zip(w, step)]
        if max(map(abs, step)) < 1e-6:
            break
    return lambda row: sum(a * (v - m) / s for a, v, m, s in zip(w[1:], row, mean, sd)), w[1:]


def groups(clips: list[dict]) -> list[list[int]]:
    """Clips of one recording that overlap in time, together (indexes): the unit of the bootstrap."""
    out, end = [], -1.0
    for i in sorted(range(len(clips)), key=lambda i: clips[i]["s"]):
        if clips[i]["s"] < end:
            out[-1].append(i)
        else:
            out.append([i])
        end = max(end, clips[i]["e"])
    return out


def examples(clips: list[dict], ok: dict, rec: str) -> list[dict]:
    """EXAMPLES accepted and rejected clips of the other recordings, in turn from each, the order by a checksum;
    a clip that overlaps a chosen one is skipped."""
    chosen = {True: [], False: []}
    for kind in (False, True):  # the rejected are few: they choose first
        queue = {q: sorted((c for c in clips if c["rec"] == q and ok[c["id"]] == kind), key=lambda c: r._tie(c["id"]))
                 for q in RECS if q != rec}
        while len(chosen[kind]) < EXAMPLES and any(queue.values()):
            for cs in queue.values():
                while cs:
                    c = cs.pop(0)
                    if all(c["rec"] != k["rec"] or c["e"] <= k["s"] or c["s"] >= k["e"] for k in chosen[True] + chosen[False]):
                        chosen[kind].append(c)
                        break
        chosen[kind] = chosen[kind][:EXAMPLES]
    return [c for pair in zip(chosen[True], chosen[False], strict=True) for c in pair]


def features(clip: dict, words: list[dict], chat: list[tuple[int, bool]]) -> list[float]:
    """In the order of FEATURES. "chat" is (second, laughter) of every message; the chat lags: 15 s after the clip count."""
    s, e = clip["s"], clip["e"]
    inside = [w for w in words if s - 0.01 <= w["s"] and w["e"] <= e + 0.01]
    here = [(t, laugh) for t, laugh in chat if s <= t < e + 15]
    lo, hi = max(0, s - r.CHAT_AROUND), e + 15 + r.CHAT_AROUND
    usual = max(1, sum(lo <= t < hi for t, _ in chat)) / (hi - lo)  # messages a second in the minutes around
    bins = [sum(b <= t < b + r.CHAT_BIN for t, _ in here) for b in range(int(s), int(e + 15), r.CHAT_BIN)]
    said = list(accumulate((w["e"] for w in inside), max))  # words of a transcript may overlap
    silence = sum(g for a, w in zip(said, inside[1:]) if (g := w["s"] - a) > 1)
    return [clip["score"], clip["window"], math.log(e - s),
            len(here) / (e + 15 - s) / usual, max(bins) / r.CHAT_BIN / usual,
            sum(laugh for _, laugh in here) / max(1, len(here)),
            sum(w.get("speaker") == "donation" for w in inside) / max(1, len(inside)),
            len(inside) / (e - s), silence / (e - s),
            min(10.0, min((w["s"] for w in words if w["s"] >= e - 0.01), default=e + 10) - e)]


# ── data ─────────────────────────────────────────────────────────────────────

def load(src: Path) -> tuple[list[dict], dict]:
    """Clips with "runs", the mean score of pass 2 and of the window over their runs, and the user's marks."""
    marks = json.loads((src / "ratings.json").read_text(encoding="utf-8"))
    out, cache = [], {}
    for c in json.loads((src / "sheet.json").read_text(encoding="utf-8")):
        if c["id"] not in marks:
            continue
        window = []
        for x in c["sources"]:
            path = src / c["rec"] / f"{x['run']}__{x['model']}.json"
            if path not in cache:
                cache[path] = json.loads(path.read_text(encoding="utf-8"))
            found = cache[path]
            # one card may stand for clips of two runs whose borders differ by up to 2 s (sheet.py)
            near = min(found["clips"], key=lambda k: abs(k["s"] - c["s"]) + abs(k["e"] - c["e"]))
            if abs(near["s"] - c["s"]) > 2 or abs(near["e"] - c["e"]) > 2:
                raise SystemExit(f"a clip of {path.name} is not in its run")
            window.append(found["windows"][near["window"]]["score"])
        out.append({"id": c["id"], "rec": c["rec"], "s": c["s"], "e": c["e"], "runs": [x["run"] for x in c["sources"]],
                    "by_run": {x["run"]: x["score"] for x in c["sources"]}, "captions": {x["run"]: x["caption"] for x in c["sources"]},
                    "score": sum(x["score"] for x in c["sources"]) / len(c["sources"]), "window": sum(window) / len(window)})
    return out, marks


def add_features(clips: list[dict]) -> None:
    for rec in {c["rec"] for c in clips}:
        words = r.read_words(r.transcript(rec, None), 0, r.DATA / "check15" / "marked" / f"{rec}.jsonl")
        text = (r.DATA / "check03" / rec / f"{rec}_chat_d1.txt").read_text(encoding="utf-8")
        chat = [(int(m[1]) * 3600 + int(m[2]) * 60 + int(m[3]), bool(r.LAUGH.search(m[4])))
                for m in map(r.CHAT_LINE.match, text.splitlines()) if m]
        for c in clips:
            if c["rec"] == rec:
                c["x"] = features(c, words, chat)


def part1(_a) -> None:
    clips, marks = load(SRC)
    out, runs = {}, {k: [c for c in clips if k in c["runs"]] for k in ("A2d", "B2d")}
    runs |= {"both": [c for c in runs["A2d"] if c in runs["B2d"]], "new": [c for c in clips if c["runs"] == ["B2d"]]}
    for name, cs in runs.items():
        m = [marks[c["id"]] for c in cs]
        good = [k["ok"] for k in m]
        # one answer may stand for the same caption of both runs: it counts for each of them
        capt = [v for c, k in zip(cs, m) for i, v in k.get("captions", {}).items()
                if name in ("both", "new") or c["captions"].get(name) == list(c["captions"].values())[int(i)]]
        bounds = [b for k in m for b in k.get("bounds") or []]
        size = [(c["e"] - c["s"], g) for c, g in zip(cs, good)]
        out[name] = {"good": [sum(good), len(good)], "by_rec": {q: sum(g for c, g in zip(cs, good) if c["rec"] == q) for q in RECS},
                     "bounds_answers": sum("bounds" in k for k in m), "bounds": {b: bounds.count(b) for b in sorted(set(bounds))},
                     "tags_bad": {t: n for t in sorted({t for k in m for t in k["tags"]}) if (n := sum(t in k["tags"] for k in m if not k["ok"]))},
                     "captions": [sum(capt), len(capt)],
                     "by_length": {t: [sum(g for d, g in size if lo <= d < hi), sum(lo <= d < hi for d, _ in size)]
                                   for t, lo, hi in (("<40", 0, 40), ("40-90", 40, 90), (">90", 90, 999))}}
        if name in ("A2d", "B2d"):
            out[name]["auc_score"] = round(auc([c["by_run"][name] for c in cs], good), 3)
    a, b, both = out["A2d"]["good"], out["B2d"]["good"], out["both"]["good"]
    out["fisher"] = {"all": fisher(*a, *b), "without_shared": fisher(a[0] - both[0], a[1] - both[1], b[0] - both[0], b[1] - both[1]),
                     "without_shared_counts": [a[0] - both[0], a[1] - both[1], b[0] - both[0], b[1] - both[1]]}
    save("part1.json", out)


def save(name: str, data: dict) -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / name).write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")
    print(json.dumps(data, ensure_ascii=False, indent=1))


def ask(a) -> None:
    clips, marks = load(SRC)
    ok = {i: m["ok"] for i, m in marks.items()}
    segs, card = {q: cp.load(q) for q in RECS}, r.card_top(r.CARD)
    text = lambda c: r.lines(segs[c["rec"]], c["s"] - 0.01, c["e"], True)  # noqa: E731
    asks = {}
    for rec in RECS:
        shown = examples(clips, ok, rec)
        assert all(c["rec"] != rec for c in shown)
        told = "\n\n".join(f"Клип {n}. Решение: {'принят' if ok[c['id']] else 'отклонён'}\n{text(c)}" for n, c in enumerate(shown, 1))
        for c in (c for c in clips if c["rec"] == rec):
            asks[c["id"]] = f"Карточка канала:\n{card}\n\nУже просмотренные клипы:\n\n{told}\n\nНовый клип:\n{text(c)}"
    journal = OUT / "examples__qwen3.5-9b.calls.jsonl"
    key = {i: zlib.crc32((SYSTEM + user).encode()) for i, user in asks.items()}
    todo = cp.left(r.read_journal(journal), key)
    print(len(todo), "to ask; the longest prompt, characters:", max(map(len, asks.values())))
    if a.dry or not todo:
        return
    # one slot with the memory of the usual four: the examples need a longer context
    r.OUT, r.PARALLEL, r.SLOT_CTX = OUT, 1, r.PARALLEL * r.SLOT_CTX
    base = r.gpu_mib()
    server, load_s = r.start_server("qwen3.5-9b", 99)
    try:
        t0 = time.time()
        for i in todo:
            reply, use = r.ask(SYSTEM, asks[i], r.SCHEMA1, 200)
            with open(journal, "a", encoding="utf-8") as f:
                f.write(json.dumps({"id": i, "key": key[i], "reply": reply, "in": use.get("prompt_tokens", 0)}, ensure_ascii=False) + "\n")
        stats = {"asked": len(todo), "load_s": round(load_s, 1), "calls_s": round(time.time() - t0, 1),
                 "gpu_base_mib": base, "gpu_peak_mib": r.gpu_mib(), "when": time.strftime("%Y-%m-%d %H:%M:%S")}
    finally:
        server.terminate()
        server.wait()
    save("ask_stats.json", stats)


def leave_one_out(clips: list[dict], ok: dict, extra=(), lam: float = LAMBDA) -> dict:
    """Way "a": every clip is scored by a model that has not seen its recording."""
    out = {}
    for rec in RECS:
        train = [c for c in [*clips, *extra] if c["rec"] != rec]
        say, _ = fit([c["x"] for c in train], [ok[c["id"]] for c in train], lam)
        out |= {c["id"]: say(c["x"]) for c in clips if c["rec"] == rec}
    return out


def measure(clips: list[dict], ok: dict, value: dict) -> dict:
    """AUC and the best TOP by recording; "auc" is the mean over recordings with enough bad clips."""
    by = {}
    for rec in RECS:
        v, k = zip(*((value[c["id"]], ok[c["id"]]) for c in clips if c["rec"] == rec))
        by[rec] = {"auc": auc(v, k), "top": top(v, k), "bad": k.count(False)}
    read = [x["auc"] for x in by.values() if x["bad"] >= MIN_BAD]
    return {"auc": sum(read) / len(read), "top": sum(x["top"] for x in by.values()), "by_rec": by}


def in_lists(clips: list[dict], ok: dict, value) -> dict:
    """The same inside one list of ten, as the application would see it: no mix of two runs, no overlapping clips.
    "value" is a function of a clip and a run."""
    out = {}
    for name in ("A2d", "B2d"):
        for rec in RECS:
            v, k = zip(*((value(c, name), ok[c["id"]]) for c in clips if c["rec"] == rec and name in c["runs"]))
            out[f"{rec} {name}"] = {"auc": auc(v, k) if k.count(False) >= MIN_BAD else None, "top": top(v, k), "bad": k.count(False)}
    read = [x["auc"] for x in out.values() if x["auc"] is not None]
    return {"auc": sum(read) / len(read), "top": sum(x["top"] for x in out.values()), "lists": out}


def quantiles(xs: list[float]) -> list[float]:
    xs = sorted(xs)
    return [xs[int(len(xs) * 0.025)], xs[int(len(xs) * 0.975)]]


def bootstrap(clips: list[dict], ok: dict, value: dict, base: dict, recs: list[str]) -> dict:
    """95 % intervals over redrawn clips (overlapping ones together) of the mean AUC and of its gain over "base"."""
    rng, own, gain, parts = random.Random(SEED), [], [], []
    for rec in recs:
        cs = [c for c in clips if c["rec"] == rec]
        parts.append((cs, groups(cs)))
    while len(own) < DRAWS:
        a, b = [], []
        for cs, gs in parts:
            pick = [cs[i]["id"] for g in rng.choices(gs, k=len(gs)) for i in g]
            k = [ok[i] for i in pick]
            a.append(auc([value[i] for i in pick], k))
            b.append(auc([base[i] for i in pick], k))
        if None in a:  # a draw without bad clips says nothing about the order
            continue
        own.append(sum(a) / len(a))
        gain.append((sum(a) - sum(b)) / len(a))
    return {"auc_95": quantiles(own), "gain_95": quantiles(gain)}


def shuffled(clips: list[dict], ok: dict, rng) -> dict:
    """The user's verdicts dealt anew inside each recording."""
    out = {}
    for rec in RECS:
        ids = [c["id"] for c in clips if c["rec"] == rec]
        out |= zip(ids, rng.sample([ok[i] for i in ids], len(ids)))
    return out


def verdict(gain: float, low: float, top_gain: float) -> str:
    """The rule written down before the count (docs/stage01/07_moments.md)."""
    if gain <= 0:
        return "no gain"
    return "works" if low > 0 and top_gain >= 0 else "not visible on these data"


def score(_a) -> None:
    clips, marks = load(SRC)
    old, old_marks = load(OLD)
    add_features(clips)
    add_features(old)
    ok = {i: m["ok"] for i, m in marks.items()}
    old_ok = {f"old {i}": m["ok"] for i, m in old_marks.items()}
    old = [{**c, "id": f"old {c['id']}"} for c in old]
    replies = {x["id"]: r.parse_pass1(x["reply"]) for x in r.read_journal(OUT / "examples__qwen3.5-9b.calls.jsonl")}
    missing = [c["id"] for c in clips if c["id"] not in replies]
    if missing:
        raise SystemExit(f"{len(missing)} clips are not asked yet: tune.py ask")
    values = {"model": {c["id"]: c["score"] for c in clips},
              "a": leave_one_out(clips, ok),
              "b": {c["id"]: (replies[c["id"]] or {"score": 50})["score"] for c in clips},
              "a_plus_old": leave_one_out(clips, ok | old_ok, old),  # the 30 older ratings, all of one recording
              "newer_run": {c["id"]: ("B2d" in c["runs"]) - ("A2d" in c["runs"]) for c in clips}}  # which run, nothing else
    read = [q for q in RECS if sum(c["rec"] == q and not ok[c["id"]] for c in clips) >= MIN_BAD]
    rng = random.Random(SEED)
    deals = [shuffled(clips, ok, rng) for _ in range(DRAWS)]
    res = {"clips": len(clips), "bad": sum(not ok[c["id"]] for c in clips), "old": [sum(old_ok.values()), len(old_ok)],
           "auc_read_on": read, "unparsed": sum(replies[c["id"]] is None for c in clips),
           "top_random": {q: TOP * sum(k) / len(k) for q in RECS for k in [[ok[c["id"]] for c in clips if c["rec"] == q]]}, "ways": {}}
    base = measure(clips, ok, values["model"])
    for name, v in values.items():
        m = measure(clips, ok, v)
        dealt = [measure(clips, d, v) for d in deals]
        m["p_auc"] = (1 + sum(x["auc"] >= m["auc"] - 1e-9 for x in dealt)) / (1 + DRAWS)
        m["p_top"] = (1 + sum(x["top"] >= m["top"] - 1e-9 for x in dealt)) / (1 + DRAWS)
        m |= bootstrap(clips, ok, v, values["model"], read)
        m["verdict"] = verdict(m["auc"] - base["auc"], m["gain_95"][0], m["top"] - base["top"])
        m["in_lists"] = in_lists(clips, ok, (lambda c, run: c["by_run"][run]) if name == "model" else lambda c, _run, v=v: v[c["id"]])
        res["ways"][name] = m
    # way "a" learns from the verdicts of other recordings, so for it the whole training is repeated on dealt ones
    refit = [measure(clips, d, leave_one_out(clips, d))["auc"] for d in deals[:REFITS]]
    res["ways"]["a"]["p_auc_refit"] = (1 + sum(x >= res["ways"]["a"]["auc"] - 1e-9 for x in refit)) / (1 + REFITS)
    res["weights_all"] = dict(zip(FEATURES, fit([c["x"] for c in clips], [ok[c["id"]] for c in clips])[1]))
    res["auc_of_one_feature"] = {f: measure(clips, ok, {c["id"]: c["x"][i] for c in clips})["auc"] for i, f in enumerate(FEATURES)}
    res["curve"] = curve(clips, ok, read)
    save("score.json", res)


def curve(clips: list[dict], ok: dict, recs: list[str]) -> dict:
    """Way "a": the mean AUC after n ratings drawn from the other recordings: mean and the middle 95 % of the draws."""
    rng, out = random.Random(SEED), {}
    for n in (10, 20, 30, 40, 50):
        got = []
        while len(got) < CURVE:
            aucs = []
            for rec in recs:
                train = rng.sample([c for c in clips if c["rec"] != rec], n)
                say, _ = fit([c["x"] for c in train], [ok[c["id"]] for c in train])
                aucs.append(auc(*zip(*((say(c["x"]), ok[c["id"]]) for c in clips if c["rec"] == rec))))
            got.append(sum(aucs) / len(aucs))
        out[n] = [sum(got) / len(got), *quantiles(got)]
    return out


def selftest(_a) -> None:
    assert auc([3, 2, 1], [True, False, True]) == 0.5 and auc([1, 1], [True, False]) == 0.5 and auc([1], [True]) is None
    assert top([9, 8, 7, 6, 5], [True, False, True, True, True], 4) == 3
    assert top([9, 5, 5, 5], [True, True, False, False], 2) == 1 + 1 / 3  # one place left for three tied clips
    assert abs(fisher(3, 4, 1, 4) - 34 / 70) < 1e-9 and abs(fisher(5, 10, 5, 10) - 1) < 1e-9  # the tea test
    x = solve([[4.0, 1.0], [1.0, 3.0]], [1.0, 2.0])
    assert abs(x[0] - 1 / 11) < 1e-9 and abs(x[1] - 7 / 11) < 1e-9
    rng = random.Random(0)
    rows = [[rng.gauss(0, 1), rng.gauss(5, 100), 7.0] for _ in range(300)]  # signal, noise, a constant feature
    ok = [rng.random() < 1 / (1 + math.exp(-2 * a)) for a, _, _ in rows]
    say, w = fit(rows, ok, 1)
    assert w[0] > 1 and abs(w[1]) < 0.4 and abs(w[2]) < 1e-9 and auc([say(q) for q in rows], ok) > 0.8, w
    grad = lambda lam: abs(fit(rows, ok, lam)[1][0])  # noqa: E731
    assert grad(1000) < grad(10) < grad(0.1)
    assert fit([[0.0], [1.0]], [True, True])[1] == [0.0]  # one kind only: no opinion, no crash
    cs = [{"s": 0, "e": 10}, {"s": 50, "e": 60}, {"s": 5, "e": 20}, {"s": 19, "e": 30}, {"s": 30, "e": 40}]
    assert groups(cs) == [[0, 2, 3], [4], [1]]
    pool = [{"id": f"{q}{i}", "rec": q, "s": i * 10.0, "e": i * 10 + 9.0} for q in RECS for i in range(12)]
    mark = {c["id"]: int(c["s"]) % 30 != 0 for c in pool}
    pool.append({"id": "twin", "rec": RECS[1], "s": 0.0, "e": 105.0})  # overlaps most of its recording
    mark["twin"] = True
    got = examples(pool, mark, RECS[0])
    assert [mark[c["id"]] for c in got] == [True, False] * EXAMPLES and all(c["rec"] != RECS[0] for c in got)
    assert {c["rec"] for c in got if not mark[c["id"]]} == set(RECS[1:]) and "twin" not in {c["id"] for c in got}
    words = [{"s": 10.0, "e": 12.0, "speaker": "donation"}, {"s": 12.5, "e": 14.0}, {"s": 18.0, "e": 20.0}, {"s": 23.0, "e": 24.0}]
    chat = [(t, t == 15) for t in range(0, 600, 10)] + [(16, True)] * 3
    f = dict(zip(FEATURES, features({"s": 10.0, "e": 20.0, "score": 80, "window": 70}, words, chat)))
    assert (f["score"], f["window"], f["tempo"], f["pauses"], f["gap"]) == (80, 70, 0.3, 0.4, 3.0), f
    assert abs(f["donation"] - 1 / 3) < 1e-9 and f["chat_laugh"] == 0.5 and f["chat_peak"] > f["chat_speed"] > 1, f  # 3 of 6
    clips = [{"id": f"{q}{i}", "rec": q, "x": [float(i % 5)], "s": i, "e": i + 1} for q in RECS for i in range(10)]
    good = {c["id"]: c["x"][0] >= 2 for c in clips}
    said = leave_one_out(clips, good)
    m = measure(clips, good, said)
    assert m["auc"] == 1 and m["top"] == 16, m
    flat = bootstrap(clips, good, said, dict.fromkeys(said, 0), list(RECS)[:1])
    assert flat["auc_95"] == [1, 1] and flat["gain_95"] == [0.5, 0.5], flat
    # the verdicts of a recording do not reach its own scores
    turned = {i: k != i.startswith(RECS[0]) for i, k in good.items()}
    assert all(abs(leave_one_out(clips, turned)[i] - v) < 1e-9 for i, v in said.items() if i.startswith(RECS[0]))
    assert sorted(shuffled(clips, good, rng).values()) == sorted(good.values())
    assert [verdict(0, 1, 1), verdict(0.1, 0.01, 0), verdict(0.1, 0.01, -1), verdict(0.1, -0.1, 1)] == [
        "no gain", "works", "not visible on these data", "not visible on these data"]
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("selftest", selftest), ("part1", part1), ("ask", ask), ("score", score)):
        sub.add_parser(name).set_defaults(fn=fn)
    sub.choices["ask"].add_argument("--dry", action="store_true", help="build the prompts, no model")
    args = ap.parse_args()
    r.low_priority()
    args.fn(args)
