"""Check 7: moments by a local language model in two passes (the OpenShorts scheme,
docs/CONCEPT.md, section 4). Run A only: transcript text, no chat, no viewer clips.

  python run.py selftest                         windows, reply parsing, borders: no model needed
  python run.py find К1-З3 --model gemma4-12b    both passes on a recording -> data folder
  python run.py find К1-З3 --model qwen3.5-9b --limit 600 --ngl 0     a short piece on the CPU
  python run.py find К1-З3 --model gemma4-12b --dry                    transcript and windows only

Input: check 6 transcript, one JSON per line: {"s", "e", "text", "words": [{"s", "e", "w", "p"}]};
only the words are used, the lines shown to the model are rebuilt from them.
Output: check07/<recording>/<run>__<model>.json - windows with scores, clips
(start, end, score, hook, caption, reason), seconds and tokens per pass.
"""
import argparse
import json
import re
import subprocess
import sys
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA, DEV, TOOLS  # noqa: E402

OUT = DATA / "check07"
ASR = "large-v3__b8"  # check 6 transcript taken by default: <recording>__<ASR>.jsonl
SERVER = TOOLS / "llama-b13588" / "llama-server.exe"
MODELS = {  # short name -> file in models\llm (version and source: docs/stage01/07_moments.md)
    "gemma4-12b": "gemma-4-12b-it-qat-q4_0.gguf",
    "qwen3.5-9b": "Qwen3.5-9B-Q6_K.gguf",
    "t-lite-2.1": "T-lite-it-2.1-Q6_K.gguf",
}
PORT = 8706
WINDOW, STEP = 90, 60  # seconds: about a minute and a half, 30 s overlap
CONTEXT_PAD = 60  # seconds of transcript added on each side of a window for pass 2
SHORTLIST = 24  # windows that go to pass 2
MIN_LEN, MAX_LEN = 10, 180  # clip length, seconds (decision of 20.12.2026)
TOP = 10  # clips per recording that go to the user (threshold 5.1)
PARALLEL, SLOT_CTX = 4, 4096  # server slots and tokens per slot

PASS1 = """Ты отбираешь моменты из записи стрима для коротких вертикальных клипов.
Тебе дают отрывок расшифровки речи длиной около полутора минут. В начале каждой строки — время \
в секундах от начала записи. Расшифровка сделана автоматически и может содержать ошибки.
Оцени отрывок числом от 0 до 100: досмотрит ли клип из него случайный зритель, который не знает \
стримера и не видел стрим. Главный критерий — заставят ли первые секунды смотреть дальше.
Высокая оценка: смешная или неожиданная реплика, яркая эмоция, законченная история, спор, \
острое мнение, развязка.
Низкая оценка: непонятно без контекста, чтение чата и донатов, приветствия, технические паузы, \
обычный комментарий к игре, «вода».
Ответь только JSON: {"score": число, "reason": "одно короткое предложение"}"""

PASS2 = """Ты выбираешь клипы из записи стрима для коротких вертикальных роликов.
Тебе дают отрывок расшифровки речи. В начале каждой строки — [начало–конец] строки в секундах \
от начала записи. Расшифровка сделана автоматически и может содержать ошибки.
Найди в отрывке от 0 до 2 моментов. Клип должен быть понятен случайному зрителю сам по себе: \
начинается с начала мысли, первые секунды цепляют, заканчивается после развязки, не обрывается \
на полуслове. Длина — от 10 секунд до 3 минут: столько, сколько нужно смыслу. \
Если достойного момента нет — верни пустой список.
Для каждого клипа:
- start — начало первой строки клипа, end — конец последней строки клипа (числа из меток);
- score — от 0 до 100, насколько клип удержит случайного зрителя;
- hook — цепляющая строка на экран в первые секунды, до 8 слов;
- caption — подпись к ролику, одно предложение, без хэштегов;
- reason — почему это момент, одно короткое предложение.
Ответь только JSON: {"clips": [{"start": число, "end": число, "score": число, "hook": "...", \
"caption": "...", "reason": "..."}]}"""

_STR = {"type": "string"}
SCHEMA1 = {"type": "object", "required": ["score", "reason"],
           "properties": {"score": {"type": "integer"}, "reason": _STR}}
SCHEMA2 = {"type": "object", "required": ["clips"], "properties": {"clips": {
    "type": "array", "maxItems": 2, "items": {
        "type": "object", "required": ["start", "end", "score", "hook", "caption", "reason"],
        "properties": {"start": {"type": "number"}, "end": {"type": "number"},
                       "score": {"type": "integer"}, "hook": _STR, "caption": _STR, "reason": _STR}}}}}


# ── scheme: pure functions, covered by selftest ──────────────────────────────

def relines(words: list[dict]) -> list[dict]:
    """Transcript lines rebuilt from words: the segments of batched recognition are about 30 s long,
    too coarse for clip borders. A line ends at the end of a sentence, at a pause over 1 s or after 15 s."""
    out = []
    for w in words:
        last = out[-1] if out else None
        if (last is None or last["text"][-1:] in ".?!…" or w["s"] - last["e"] > 1 or w["e"] - last["s"] > 15):
            out.append({"s": w["s"], "e": w["e"], "text": w["w"].strip()})
        else:
            last["e"], last["text"] = w["e"], f"{last['text']} {w['w'].strip()}"
    return out


def windows(segments: list[dict]) -> list[dict]:
    """Windows of WINDOW seconds every STEP seconds; a segment belongs to a window by its start."""
    if not segments:
        return []
    out, t, last = [], 0, segments[-1]["s"]
    while t <= last:
        if any(t <= g["s"] < t + WINDOW for g in segments):
            out.append({"i": len(out), "s": t, "e": t + WINDOW})
        t += STEP
    return out


def lines(segments: list[dict], s: float, e: float, with_end: bool) -> str:
    rows = [g for g in segments if s <= g["s"] < e]
    if with_end:
        return "\n".join(f"[{g['s']:.0f}–{g['e']:.0f}] {g['text'].strip()}" for g in rows)
    return "\n".join(f"[{g['s']:.0f}] {g['text'].strip()}" for g in rows)


def parse_json(reply: str) -> dict | None:
    """The JSON object of a model reply: reasoning blocks, code fences and chatter around it are dropped."""
    reply = re.sub(r"<think>.*?</think>", "", reply, flags=re.S)
    a, b = reply.find("{"), reply.rfind("}")
    if a < 0 or b < a:
        return None
    try:
        obj = json.loads(reply[a:b + 1])
    except ValueError:
        return None
    return obj if isinstance(obj, dict) else None


def _score(x) -> int | None:
    if isinstance(x, bool) or not isinstance(x, (int, float)):
        return None
    return max(0, min(100, round(x)))


def parse_pass1(reply: str) -> dict | None:
    obj = parse_json(reply) or {}
    score = _score(obj.get("score"))
    if score is None:
        return None
    return {"score": score, "reason": str(obj.get("reason", "")).strip()}


def parse_pass2(reply: str) -> list[dict] | None:
    """Clips of a reply; None if the reply is not the expected JSON. A clip without numbers is skipped."""
    obj = parse_json(reply)
    if obj is None or not isinstance(obj.get("clips"), list):
        return None
    out = []
    for c in obj["clips"]:
        if not isinstance(c, dict):
            continue
        score = _score(c.get("score"))
        s, e = c.get("start"), c.get("end")
        if score is None or _score(s) is None or _score(e) is None:
            continue
        out.append({"s": float(s), "e": float(e), "score": score,
                    **{k: str(c.get(k, "")).strip() for k in ("hook", "caption", "reason")}})
    return out


def fit(clip: dict, words: list[dict], lo: float, hi: float) -> dict | None:
    """Borders to words: start to the nearest word start, end to the nearest word end, inside the
    context [lo, hi] the model has seen. Longer than MAX_LEN is cut at a word; shorter than MIN_LEN is dropped."""
    inside = [w for w in words if lo <= w["s"] and w["e"] <= hi]
    if not inside:
        return None
    s = min(inside, key=lambda w: abs(w["s"] - clip["s"]))["s"]
    ends = [w["e"] for w in inside if w["e"] > s]
    e = min(ends, key=lambda x: abs(x - clip["e"]))
    if e - s > MAX_LEN:
        e = max(x for x in ends if x - s <= MAX_LEN)
    if e - s < MIN_LEN:
        return None
    return {**clip, "s": round(s, 2), "e": round(e, 2)}


def no_overlaps(clips: list[dict]) -> list[dict]:
    """Best first; a clip that intersects a better one is removed."""
    kept = []
    for c in sorted(clips, key=lambda c: -c["score"]):
        if all(c["e"] <= k["s"] or c["s"] >= k["e"] for k in kept):
            kept.append(c)
    return kept


def shortlist(scored: list[dict]) -> list[dict]:
    """Best windows for pass 2; a neighbour of a chosen window is skipped: pass 2 sees it as context."""
    chosen = []
    for w in sorted(scored, key=lambda w: -w["score"]):
        if len(chosen) < SHORTLIST and all(abs(w["i"] - c["i"]) > 1 for c in chosen):
            chosen.append(w)
    return chosen


# ── model: llama.cpp server on localhost ─────────────────────────────────────

def ask(system: str, user: str, schema: dict, max_tokens: int) -> tuple[str, dict]:
    body = {"messages": [{"role": "system", "content": system}, {"role": "user", "content": user}],
            "temperature": 0, "seed": 1, "max_tokens": max_tokens,
            "response_format": {"type": "json_schema", "json_schema": {"name": "reply", "schema": schema}},
            "chat_template_kwargs": {"enable_thinking": False}}
    req = urllib.request.Request(f"http://127.0.0.1:{PORT}/v1/chat/completions",
                                 json.dumps(body).encode(), {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=600) as r:
        d = json.load(r)
    return d["choices"][0]["message"].get("content") or "", d.get("usage", {})


def start_server(model: str, ngl: int) -> tuple[subprocess.Popen, float]:
    OUT.mkdir(parents=True, exist_ok=True)
    t = time.time()
    log = open(OUT / "llama-server.log", "w", encoding="utf-8")
    p = subprocess.Popen([str(SERVER), "-m", str(DEV / "models" / "llm" / MODELS[model]),
                          "-ngl", str(ngl), "-c", str(PARALLEL * SLOT_CTX), "-np", str(PARALLEL),
                          "--host", "127.0.0.1", "--port", str(PORT), "--no-webui", "--reasoning-budget", "0",
                          *(["--device", "none"] if ngl == 0 else [])],  # CPU run: leave the video card alone
                         stdout=log, stderr=subprocess.STDOUT)
    while True:
        if p.poll() is not None:
            sys.exit(f"llama-server exited with {p.returncode}: see {log.name}")
        try:
            urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health", timeout=2)
            return p, time.time() - t
        except OSError:
            time.sleep(1)


def gpu_mib() -> int | None:
    r = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                       capture_output=True, text=True)
    return int(r.stdout.split()[0]) if r.returncode == 0 else None


def transcript(rec: str, path: str | None) -> Path:
    """The working choice of check 6 (large-v3, batched) unless another file is named."""
    p = Path(path) if path else DATA / "check06" / "transcripts" / f"{rec}__{ASR}.jsonl"
    if not p.exists():
        sys.exit(f"no transcript {p.name}: name one with --transcript")
    return p


def find(a) -> None:
    src = transcript(a.rec, a.transcript)
    segs = [json.loads(x) for x in src.read_text(encoding="utf-8").splitlines() if x.strip()]
    words = [w for g in segs for w in g["words"] if not a.limit or w["e"] <= a.limit]
    segs = relines(words)
    wins = windows(segs)
    if a.dry:
        chars = sum(len(lines(segs, w["s"], w["e"], False)) for w in wins)
        print(json.dumps({"rec": a.rec, "transcript": src.name, "segments": len(segs), "words": len(words),
                          "audio_s": segs[-1]["e"], "windows": len(wins), "pass1_chars": chars}, ensure_ascii=False))
        return
    tokens = {"p1_in": 0, "p1_out": 0, "p2_in": 0, "p2_out": 0}
    bad = {"p1": 0, "p2": 0, "p2_clips_dropped": 0}
    gpu_base = gpu_mib()
    server, load_s = start_server(a.model, a.ngl)
    try:
        def one(w):
            reply, use = ask(PASS1, lines(segs, w["s"], w["e"], False), SCHEMA1, 200)
            return w, parse_pass1(reply), use

        def two(w):
            lo, hi = w["s"] - CONTEXT_PAD, w["e"] + CONTEXT_PAD
            reply, use = ask(PASS2, lines(segs, lo, hi, True), SCHEMA2, 900)
            return w, parse_pass2(reply), use, lo, hi

        t = time.time()
        with ThreadPoolExecutor(PARALLEL) as pool:
            for w, got, use in pool.map(one, wins):
                bad["p1"] += got is None
                w.update(got or {"score": 0, "reason": "reply not parsed"})
                tokens["p1_in"] += use.get("prompt_tokens", 0)
                tokens["p1_out"] += use.get("completion_tokens", 0)
            p1_s, t = time.time() - t, time.time()
            clips = []
            for w, got, use, lo, hi in pool.map(two, shortlist(wins)):
                bad["p2"] += got is None
                tokens["p2_in"] += use.get("prompt_tokens", 0)
                tokens["p2_out"] += use.get("completion_tokens", 0)
                for c in got or []:
                    c = fit({**c, "window": w["i"]}, words, lo, hi)
                    bad["p2_clips_dropped"] += c is None
                    clips += [c] if c else []
            p2_s = time.time() - t
        gpu_peak = gpu_mib()
    finally:
        server.terminate()
    clips = no_overlaps(clips)
    audio_s = segs[-1]["e"] if segs else 0
    run = {"rec": a.rec, "run": a.run, "model": a.model, "file": MODELS[a.model], "transcript": src.name,
           "limit_s": a.limit, "ngl": a.ngl, "audio_s": audio_s, "windows": len(wins),
           "shortlist": min(SHORTLIST, len(wins)), "clips": len(clips), "load_s": round(load_s, 1),
           "p1_s": round(p1_s, 1), "p2_s": round(p2_s, 1),
           "s_per_hour": round((p1_s + p2_s) / audio_s * 3600, 1) if audio_s else None,
           **tokens, "unparsed": bad, "gpu_base_mib": gpu_base, "gpu_peak_mib": gpu_peak,
           "when": time.strftime("%Y-%m-%d %H:%M:%S")}
    tag = f"{a.run}__{a.model}" + (f"__first{a.limit}s" if a.limit else "")
    out = OUT / a.rec / f"{tag}.json"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps({"run": run, "windows": wins, "clips": clips}, ensure_ascii=False, indent=1),
                   encoding="utf-8")
    with open(OUT / "runs.jsonl", "a", encoding="utf-8") as f:
        f.write(json.dumps(run, ensure_ascii=False) + "\n")
    print(json.dumps(run, ensure_ascii=False))


# ── selftest ─────────────────────────────────────────────────────────────────

# Reply shapes: the first of each kind is what the trial run returned (text replaced, no names);
# the rest are the ways a reply can break.
RECORDED1 = [
    ('{"score": 35, "reason": "Обычный комментарий к игре без яркой развязки."}', 35),
    ('<think>\nОтрывок про настройки.\n</think>\n\n```json\n{"score": 12, "reason": "Техническая пауза."}\n```', 12),
    ('Вот оценка: {"score": 140, "reason": "Смешно"} Надеюсь, помог!', 100),
    ('{"score": "высокая"}', None),
    ('{"score": 70, "reason": "оборвано', None),
]
RECORDED2 = ('{"clips": [{"start": 100, "end": 131, "score": 80, "hook": "Он не ожидал такого", '
             '"caption": "Стример проигрывает спор за десять секунд.", "reason": "Неожиданная развязка."}, '
             '{"start": "?", "end": 150, "score": 50, "hook": "", "caption": "", "reason": ""}]}')


def selftest(_a) -> None:
    segs = [{"s": float(t), "e": t + 9.0, "text": f"строка {t}",
             "words": [{"s": float(t + k), "e": t + k + 0.8, "w": "слово"} for k in range(0, 9, 3)]}
            for t in list(range(0, 200, 10)) + list(range(400, 460, 10))]
    words = [w for g in segs for w in g["words"]]
    said = [{"s": 0.0, "e": 0.5, "w": "Раз."}, {"s": 0.6, "e": 1.0, "w": " два"}, {"s": 1.1, "e": 1.5, "w": "три"},
            {"s": 3.0, "e": 3.4, "w": "после"}, {"s": 3.5, "e": 19.0, "w": "долго"}, {"s": 19.1, "e": 19.5, "w": "ещё"}]
    assert [(g["s"], g["e"], g["text"]) for g in relines(said)] == [
        (0.0, 0.5, "Раз."), (0.6, 1.5, "два три"), (3.0, 3.4, "после"), (3.5, 19.0, "долго"), (19.1, 19.5, "ещё")]
    wins = windows(segs)
    assert [w["s"] for w in wins] == [0, 60, 120, 180, 360, 420], wins  # silence gives no windows
    assert lines(segs, 0, 20, False) == "[0] строка 0\n[10] строка 10"
    assert lines(segs, 0, 10, True) == "[0–9] строка 0"
    for reply, want in RECORDED1:
        got = parse_pass1(reply)
        assert (got and got["score"]) == want, (reply, got)
    clips = parse_pass2(RECORDED2)
    assert len(clips) == 1 and clips[0]["s"] == 100 and clips[0]["hook"], clips
    assert parse_pass2("нет клипов") is None and parse_pass2('{"clips": []}') == []
    c = fit({"s": 101.0, "e": 131.0, "score": 80}, words, 60, 240)
    assert (c["s"], c["e"]) == (100.0, 130.8), c  # nearest word start and nearest word end
    assert fit({"s": 100.0, "e": 104.0, "score": 80}, words, 60, 240) is None  # shorter than 10 s
    long = fit({"s": 0.0, "e": 900.0, "score": 80}, words, 0, 500)
    assert long["e"] - long["s"] <= MAX_LEN and long["e"] == 176.8, long
    assert fit({"s": 300.0, "e": 330.0, "score": 80}, words, 290, 340) is None  # no words in the context
    kept = no_overlaps([{"s": 0, "e": 30, "score": 50}, {"s": 20, "e": 60, "score": 90}, {"s": 60, "e": 80, "score": 10}])
    assert [k["score"] for k in kept] == [90, 10], kept
    scored = [{"i": i, "score": s} for i, s in enumerate([90, 95, 10, 80, 85])]
    assert [w["i"] for w in shortlist(scored)] == [1, 4], shortlist(scored)  # 0 and 3 are neighbours
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("selftest").set_defaults(fn=selftest)
    f = sub.add_parser("find")
    f.add_argument("rec")
    f.add_argument("--model", required=True, choices=MODELS)
    f.add_argument("--run", default="A", help="run letter of the plan; only A (text alone) exists so far")
    f.add_argument("--transcript", help="transcript file, if the recording has several")
    f.add_argument("--limit", type=int, default=0, help="first N seconds only")
    f.add_argument("--ngl", type=int, default=99, help="layers on the video card; 0 = CPU")
    f.add_argument("--dry", action="store_true", help="read the transcript and cut the windows, no model")
    f.set_defaults(fn=find)
    args = ap.parse_args()
    args.fn(args)
