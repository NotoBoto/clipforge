"""Check 7, three models on one question: Qwen, T-lite and Gemma answer "is this clip good" about the clips the user has
rated already. The request, the clips and the measure are "v1" of chat_text.py. A measurement; run.py does not call it.

  python model_compare.py selftest                 no model, no data needed
  python model_compare.py dry                      builds every request; numbers only; tokens by the vocabularies, on the processor
  python model_compare.py chance                   how often the bar is passed, by the real AUC; about 15 minutes, no model
  python model_compare.py chosen                   what the choice of the clips by Qwen alone does to two equal models
  python model_compare.py run --model qwen3.5-9b   one model under the guard of clip_end.py; a rerun continues where it stopped
  python model_compare.py count                    the bar; refuses while an answer of any model is missing

The rules, the bar and the reasons: docs/stage01/07_model_compare.md.
"""
import argparse
import hashlib
import json
import random
import tempfile
import time
from pathlib import Path
from statistics import NormalDist, median
from unittest import mock

import chat_text as ct
import clip_end as ce
import run as r

OUT = ct.DATA7 / "model_compare_2512"
BASE = ce.MODEL
FROZEN = "f95fed1eba650c829f8e5a88193ea654df4fc1dcf44e8d96f2444f46c527ac2a"  # sha256, see "frozen"
MODELS = {  # sha256 of the file; the end of a turn, text and token: a separator for counting tokens
    BASE: ("91898433cf5ce0a8f45516a4cc3e9343b6e01d052d01f684309098c66a326c59", "<|im_end|>", 248046),
    "t-lite-2.1": ("dc0105864283cd3707aa1a788356a05b47c741e7c33bddcbaec9633279d37262", "<|im_end|>", 151644),
    "gemma4-12b": ("93567e57a8fe10b23569b9d9ec38cd005deedf71e29477c421a4b83f418a538b", "<turn|>", 106),
}
OTHERS = [m for m in MODELS if m != BASE]
MEANS = {"qwen + t-lite": [BASE, "t-lite-2.1"], "qwen + gemma": [BASE, "gemma4-12b"], "all three": list(MODELS)}  # outside the bar


def journal(model: str) -> Path:
    return OUT / f"{model}.calls.jsonl"


def snapped() -> list[dict]:
    """The rated sheet of run A, outside the bar: its borders are words, here they move to the nearest borders of lines."""
    out = []
    for c in ct.rated([ce.OLD]):
        segs = ce.lines_of(c["rec"])
        s, e = (min((g[k] for g in segs), key=lambda x: abs(x - c[k])) for k in ("s", "e"))
        out.append({**c, "s": s, "e": e, "moved": max(abs(s - c["s"]), abs(e - c["e"]))})
    return out


def text(c: dict) -> str:
    return ct.user("v1", c["card"], c["text"], [], None)


def frozen(old: list[dict]) -> str:
    """chat_text.py has a checksum of its own for the 142 clips; here also the models and the sheet of run A."""
    every = [ct.FROZEN, MODELS, ct.RATE, [[c["id"], c["good"], text(c)] for c in old]]
    return hashlib.sha256(json.dumps(every, ensure_ascii=False).encode()).hexdigest()


def ready() -> tuple[list[dict], list[dict]]:
    main, old = ct.ready(), ct.prepare(snapped())
    if frozen(old) != FROZEN:
        raise SystemExit("the requests or the ratings are not the frozen ones")
    return main, old


# ── the run ──────────────────────────────────────────────────────────────────

def rate(question: str) -> dict:
    """The answer as in chat_text.py, and whether the model wanted to say one of the two words at all."""
    seen = []

    def chat(*a, **more):
        seen.append(r.chat(*a, **more))
        return seen[-1]
    row = ct.rate(question, chat)
    top = seen[0]["choices"][0]["logprobs"]["content"][0]["top_logprobs"]
    words = [x["token"].strip().lower() for x in top]
    first = max(top, key=lambda x: x["logprob"])["token"].strip().lower()
    return {**row, "both": {"да", "нет"} <= set(words), "asked": first in ("да", "нет")}  # asked: the likeliest token is one of the two


def ask(a) -> None:
    """The calls; started by "run", which watches the video card."""
    questions = {c["id"]: text(c) for part in ready() for c in part}
    rows = r.read_journal(journal(a.model))
    todo = [i for i, q in questions.items() if not ct.recall(rows, i, ct.key(ct.RATE, q))]
    if not todo:
        return print("done before, nothing to ask")
    r.OUT, r.PARALLEL, r.SLOT_CTX = OUT / a.model, 1, ct.CTX  # the log of every server is kept
    server, _ = r.start_server(a.model, 99)
    try:
        for i in todo:
            t = time.time()
            row = {"id": i, "key": ct.key(ct.RATE, questions[i]), **rate(questions[i]), "sec": round(time.time() - t, 2)}
            with open(journal(a.model), "a", encoding="utf-8") as f:
                f.write(json.dumps(row, ensure_ascii=False) + "\n")
    finally:
        server.terminate()
        server.wait()
    print(len(todo), "asked")


def sheet_sums() -> str:
    return f"{ct.sheet_sums()} {ce.sheet_sums()}"  # the second one has the sheet of run A


def run(a) -> None:
    ready()
    with open(r.DEV / "models" / "llm" / r.MODELS[a.model], "rb") as f:
        if hashlib.file_digest(f, "sha256").hexdigest() != MODELS[a.model][0]:
            raise SystemExit("the file of the model is not the frozen one")
    ce.guard(OUT, "ask", "--model", a.model, script=__file__, sheet_sums=sheet_sums)


# ── the count ────────────────────────────────────────────────────────────────

def scored(clips: list[dict], rows: dict[str, list[dict]]) -> list[dict]:
    """The clips with the score of every model and the mean places; refuses while an answer is missing."""
    out = [{**c, **{m: (ct.recall(rows[m], c["id"], ct.key(ct.RATE, text(c))) or ct.refuse())["score"] for m in MODELS}} for c in clips]
    for c in out:
        same = [x for x in out if x["rec"] == c["rec"]]  # places, not scores: the scales of the models differ
        place = {m: sum(ct.win(c, x, m) for x in same) / len(same) for m in MODELS}
        c.update({k: sum(place[m] for m in ms) / len(ms) for k, ms in MEANS.items()})
    return out


def against(clips: list[dict], names, n: int) -> dict:
    ps, recs = ct.pairs(clips)
    ws, out = ct.draws(recs, n), {}
    for v in names:
        d, (lo, hi) = ct.gain(ps, ws, v, BASE)
        out[v] = {"auc": ct.within(clips, v), "gain": d, "interval": [lo, hi]}
    return out


def verdict(clips: list[dict], n: int = 4000) -> dict:
    return {v: {**x, "passed": ct.better(x["auc"], x["gain"], x["interval"][0])} for v, x in against(clips, OTHERS, n).items()}


def short(x):
    """Three digits, for the report only."""
    if isinstance(x, dict):
        return {k: short(v) for k, v in x.items()}
    return [short(v) for v in x] if isinstance(x, list) else round(x, 3) if isinstance(x, float) else x


def count(_a) -> None:
    main, old = ready()
    rows = {m: r.read_journal(journal(m)) for m in MODELS}
    clips, old = scored(main, rows), scored(old, rows)
    saved = r.read_journal(ct.JOURNAL)
    before = [{**c, "saved": ct.recall(saved, f"v1|{c['id']}", ct.key(ct.RATE, text(c)))["score"]} for c in clips]
    ids = {c["id"] for c in clips}
    result = short({
        "clips": len(clips), BASE: ct.within(clips, BASE), "the bar": verdict(clips), "outside the bar": {
            "mean places": against(clips, MEANS, 4000),
            "recordings": {rec: {v: ct.within([c for c in clips if c["rec"] == rec], v) for v in [*MODELS, *MEANS]} for rec in sorted({c["rec"] for c in clips})},
            "sheet of run A": {"clips": len(old), BASE: ct.within(old, BASE), **against(old, OTHERS, 4000)},
            "Qwen in the run of the chat": {"auc": ct.within(before, "saved"), "largest difference": max(abs(c["saved"] - c[BASE]) for c in before)},
            "answers": {m: {"yes more likely, good / bad": [sum(c[m] > 0 for c in clips if c["good"] is g) for g in (True, False)],
                            "only one of the words listed": sum(not x["both"] for x in rows[m] if x["id"] in ids),
                            "another word the likeliest": sum(not x["asked"] for x in rows[m] if x["id"] in ids),
                            "distinct scores": len({c[m] for c in clips})} for m in MODELS}}})
    (OUT / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=1))


# ── without a model ──────────────────────────────────────────────────────────

def chance(a) -> None:
    ct.chance(a, bases=(0.6, 0.635), rhos=(0.3, 0.5, 0.7))  # 0.635 - Qwen on these clips; different models err less alike


def chosen(_a, n: int = 150000, top: float = 0.07) -> None:
    """Two equal models rate every moment of a recording; the clips are the best ones by a score of Qwen that is like its
    answer here ("own"). What the measure says about each on the chosen clips alone."""
    rng = random.Random(1)
    for true, good in ((0.7, 0.4), (0.75, 0.3), (0.8, 0.2)):  # about 70 % of the chosen are good, as in the sheets
        shift = NormalDist().inv_cdf(true) * 2 ** 0.5
        for own in (0.5, 0.7, 0.9):
            row = {}
            for rho in (0.3, 0.5, 0.7):
                every = []
                for _ in range(n):
                    g, q = rng.random() < good, rng.gauss(0, 1)
                    pick, other = (k * q + (1 - k * k) ** 0.5 * rng.gauss(0, 1) + shift * g for k in (own, rho))
                    every.append((pick, g, q + shift * g, other))
                best = sorted(every, reverse=True)[:int(n * top)]
                yes, no = ([x for x in best if x[1] is g] for g in (True, False))
                pairs = list(zip(rng.choices(yes, k=100000), rng.choices(no, k=100000)))
                row[rho] = [round(sum(y[k] > x[k] for y, x in pairs) / len(pairs), 2) for k in (2, 3)]
            print(f"both models {true} on all moments, own {own}; rho -> [Qwen, the other] on the chosen:", row, flush=True)


def dry(_a) -> None:
    main, old = ct.prepare(ct.rated()), ct.prepare(snapped())
    assert ct.frozen(main) == ct.FROZEN, "the requests or the ratings of chat_text.py have changed"
    print(f"{len(main)} clips, {len(ct.pairs(main)[0])} pairs; sheet of run A: {len(old)} clips, {sum(c['good'] for c in old)} good,",
          f"{len(ct.pairs(old)[0])} pairs, borders moved by at most {max(c['moved'] for c in old):.2f} s,",
          f"{sum(any(x['rec'] == c['rec'] and x['s'] < c['e'] and x['e'] > c['s'] for x in main) for c in old)} overlap the 142")
    questions = list({c["id"]: ct.RATE + text(c) for c in main + old}.values())
    for m, (_, end, code) in MODELS.items():
        assert ct.tokens(["", "Да", "Нет"], m, end, code)[1:] == [1, 1], "a word is not one token"
        n = [x + 20 for x in ct.tokens(questions, m, end, code)]  # and the marks of the roles
        assert max(n) + 1 < ct.CTX, "the slot is too small"
        print(f"{m}: {len(n)} requests, tokens {min(n)} / {median(n):.0f} / {max(n)}, in all {sum(n)}; each word is one token")
    print("frozen:", got := frozen(old), "as in the code" if got == FROZEN else "NOT as in the code")


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest(_a) -> None:
    def refused(what, part, *args):
        try:
            what(*args)
        except SystemExit as e:
            assert part in str(e), e
        else:
            raise AssertionError(f"must refuse: {part}")
    clips = [{"rec": rec, "s": 100 * i, "e": 100 * i + 30, "good": i % 3 > 0, "id": f"{rec}{i}", "card": "к", "text": f"т{rec}{i}"} for rec in "xyz" for i in range(12)]
    old = [{**clips[0], "id": "old", "text": "старый"}, {**clips[1], "id": "old1", "text": "старый1"}]
    a, said, port = argparse.Namespace(model="t-lite-2.1"), [], []

    def fake(talk, n, **more):
        said.append(talk)
        if len(said) == 5:
            raise OSError("crash")
        if a.model == "gemma4-12b":  # knows the answer; the others say one thing about everything
            good = next(c["good"] for c in clips + old if text(c) == talk[1]["content"])
        lp = [{"token": "Да", "logprob": -0.1 if a.model != "gemma4-12b" or good else -3}, {"token": "Нет", "logprob": -2.5}]
        return {"choices": [{"logprobs": {"content": [{"top_logprobs": lp}]}}], "usage": {"prompt_tokens": 1}}
    with tempfile.TemporaryDirectory() as d, mock.patch.multiple(ct, JOURNAL=Path(d) / "saved.jsonl"), \
            mock.patch.dict(globals(), OUT=Path(d), ready=lambda: (clips, old)), \
            mock.patch.multiple(r, chat=fake, start_server=lambda m, _: (port.append(m), (mock.Mock(), 0))[1], OUT=None, PARALLEL=4, SLOT_CTX=1):
        try:
            ask(a)
            raise AssertionError("no crash")
        except OSError:
            pass
        ask(a)  # goes on where it stopped
        assert len(said) == len(clips) + 2 + 1 and len(r.read_journal(journal(a.model))) == len(clips) + 2
        assert r.server_size() == ["-c", str(ct.CTX), "-np", "1"] and said[0][0]["content"] == ct.RATE
        refused(count, "not finished", None)
        lp = lambda *xs: mock.patch.object(r, "chat", lambda *_, **more: {"choices": [{"logprobs": {"content": [{"top_logprobs": [  # noqa: E731
            {"token": t, "logprob": p} for t, p in xs]}]}}], "usage": {"prompt_tokens": 1}})
        with lp(("Клип", -0.9), (" да", -1.5), ("ДА", -1.6)):
            assert (x := rate("т"))["both"] is False and x["asked"] is False
        with lp(("Клип", -1.5), ("Нет", -0.9), ("Да", -2)):
            assert (x := rate("т"))["both"] is True and x["asked"] is True
        for a.model in (BASE, "gemma4-12b"):
            ask(a)
        assert port == ["t-lite-2.1", "t-lite-2.1", BASE, "gemma4-12b"]
        ct.JOURNAL.write_text("".join(json.dumps({"id": f"v1|{c['id']}", "key": ct.key(ct.RATE, text(c)), "score": 2.4}) + "\n" for c in clips), encoding="utf-8")
        with mock.patch("builtins.print"):
            count(None)
        got = json.loads((Path(d) / "result.json").read_text(encoding="utf-8"))
        assert got["the bar"]["gemma4-12b"]["passed"] and not got["the bar"]["t-lite-2.1"]["passed"] and got[BASE] == 0.5
        assert got["outside the bar"]["mean places"]["qwen + gemma"]["auc"] == 1 and "passed" not in got["outside the bar"]["mean places"]["all three"]
        assert got["outside the bar"]["Qwen in the run of the chat"]["largest difference"] == 0
        refused(scored, "another request", [{**clips[0], "text": "другой"}], {m: r.read_journal(journal(m)) for m in MODELS})
        with mock.patch.object(ce, "guard") as guard, mock.patch.object(r, "DEV", Path(d)):
            (Path(d) / "models" / "llm").mkdir(parents=True)
            (Path(d) / "models" / "llm" / r.MODELS[a.model]).write_bytes(b"another")
            refused(run, "file of the model", a)
            with mock.patch.dict(MODELS, {a.model: (hashlib.sha256(b"another").hexdigest(), "", 0)}):
                run(a)
        guard.assert_called_once_with(Path(d), "ask", "--model", a.model, script=__file__, sheet_sums=sheet_sums)
    with mock.patch.multiple(ct, ready=lambda: [], prepare=lambda _: old), mock.patch.dict(globals(), snapped=lambda: []):
        refused(ready, "not the frozen")  # a changed rating or request of run A; the 142 have the check of chat_text.py
        assert frozen(old) != frozen([{**old[0], "good": not old[0]["good"]}, old[1]])
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=(steps := {f.__name__: f for f in (selftest, dry, chance, chosen, run, ask, count)}))
    ap.add_argument("--model", choices=list(MODELS))
    args = ap.parse_args()
    if args.cmd in ("run", "ask") and not args.model:
        ap.error("--model is needed")
    r.low_priority()
    steps[args.cmd](args)
