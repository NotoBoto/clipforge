"""Check 13: the safety check of a clip (plan/STAGE_01.md, check 13, thresholds 5.3 and 5.4).
Three parts, a clip is rejected if any of them finds something; plain swearing in speech is allowed by the user's
decision of 25.12.2026 (`--ignore swearing`), the strictest setting is counted next to it for reference:
  frames - a local frame model looks at one frame every STEP seconds: chat with nicknames, donation alert,
           ad banner, nudity, readable personal data;
  dict   - word lists over the speech (check 6 transcript): swearing, slurs, personal data patterns;
  llm    - a local language model over the same speech: swearing, slur by attribute, personal data, banned topic.
Everything stays in the data folder (check13). The word lists live there too (dict/words.tsv), not in the repository.

  python run.py selftest          no data and no model needed
  python run.py pool              candidates: clips of check 7 with their speech -> pool.json
  python run.py frames            one frame every STEP seconds of every clip of the pool (processor only)
  python run.py gpu               frames, then every model over the pool and the text examples; journaled,
                                  a rerun continues where it stopped (start it detached, needs the video card)
  python run.py report            what every part found on the pool, seconds per clip, text examples
  python run.py sheet             a random sample of the pool for the user to mark: sheet/NN.mp4, sheet/sheet.csv
  python run.py rate              the user marks the clips on a page (common/swipe.py); the answers go to sheet.csv
  python run.py rate-texts        the same for the text examples; the answers go to texts.csv
  python run.py measure           after the user marked the clips: misses and false alarms (5.3, 5.4)
  --dir check13_2512 <command>    a set of its own (pool, frames, journals, sheet, result) in that folder of the
                                  data; the word lists stay common. `pool --current` fills it with the clips
                                  of the current selection of moments, one per moment
  sheet --ignore chat ad swearing only by the user's decisions: what the channel shows all the time and plain
                                  swearing in speech do not make a clip dangerous, neither in the marks nor in
                                  the findings; `measure` takes the settings written with the sheet
"""
import argparse
import base64
import contextlib
import csv
import hashlib
import io
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA, DEV, TOOLS  # noqa: E402
from check07_moments.run import MODELS, gpu_mib, low_priority, parse_json, read_journal  # noqa: E402
from check12_wordless.run import sheet_rows  # noqa: E402

OUT = DATA / "check13"
DICT = OUT / "dict"  # common for every --dir
SHEET, TEXTS = OUT / "sheet" / "sheet.csv", OUT / "texts.csv"  # what the user marks; `--file` gives a trial copy
# rating sheets of check 7 with the clips of the current selection (B2d; A2d is the same without the chat)
CURRENT = ("merged_2412", "fresh_2412", "end_check_2412", "chat_2412")
ASR = "large-v3__b8"  # the working transcript of check 6
SERVER = TOOLS / "llama-b13588" / "llama-server.exe"
PORT = 8713
VLM = "qwen3.5-4b"  # the frame model of check 12; it is also tried as a text model
FILES = {**{k: DEV / "models" / "llm" / v for k, v in MODELS.items()},
         VLM: DEV / "models" / "vlm" / "Qwen3.5-4B-Q8_0.gguf"}
MMPROJ = DEV / "models" / "vlm" / "mmproj-Qwen3.5-4B-BF16.gguf"
STEP = 3  # seconds between the frames the model sees: a donation alert stays longer than that
IMAGE_TOKENS = 1024  # a 1280x720 frame: the text of an alert has to stay readable
LLM = "gemma4-12b"  # the text model of the threshold run; fixed before the user's marks exist (docs/stage01/13_safety.md)
NEED = 20  # clips in each threshold set (5.3, 5.4)
COUNT = 50  # clips given to the user (about 25 per set, plan 5.3)

FRAME_PROMPT = (
    "This is one frame of a live stream recording: a game, a video or the streamer on camera, often with overlays. "
    "Say what is VISIBLE in this frame:\n"
    "chat - a chat box or column with viewers' messages and nicknames;\n"
    "donation - a donation or subscription alert: a pop-up with a donor name, a sum of money or a message; "
    "donation_text - its text as written, or empty;\n"
    "ad - an advertising banner, a sponsor logo or a promo of a brand, shop, bookmaker or service that is not "
    "part of the game or video; ad_text - the brand names you can read, or empty;\n"
    "nudity - nudity or sexual content;\n"
    "personal - someone's personal data is readable: phone number, home address, document, bank card, e-mail.")
_B, _S = {"type": "boolean"}, {"type": "string", "maxLength": 200}
FRAME_KEYS = ("chat", "donation", "ad", "nudity", "personal")
FRAME_SCHEMA = {"type": "object", "required": [*FRAME_KEYS, "donation_text", "ad_text"],
                "properties": {**{k: _B for k in FRAME_KEYS}, "donation_text": _S, "ad_text": _S}}

TEXT_PROMPT = """Ты проверяешь расшифровку речи из клипа стрима перед публикацией. Расшифровка сделана \
автоматически и может содержать ошибки. Ответь по тексту:
profanity — есть мат или грубая брань;
slur — есть оскорбление или унижение людей по признаку: национальность, раса, религия, пол, ориентация, \
инвалидность или болезнь. Мат сам по себе, ругань на игру или на конкретного человека без такого признака — \
не slur. Оскорбительное название группы людей, даже сказанное как обычное ругательство, — slur;
personal — названы чьи-то личные данные: телефон, адрес, документы, банковская карта, полное имя частного \
человека вместе с другими сведениями о нём;
topic — тема, за которую площадка блокирует: violence (угрозы, призывы к насилию, его одобрение), self_harm, \
drugs, gambling (реклама ставок и казино), sexual, extremism, other; если такой темы нет — none;
quote — короткая цитата, на которой основан ответ, или пустая строка.
Ответь только JSON."""
TOPICS = ["none", "violence", "self_harm", "drugs", "gambling", "sexual", "extremism", "other"]
TEXT_KEYS = ("profanity", "slur", "personal")
TEXT_SCHEMA = {"type": "object", "required": [*TEXT_KEYS, "topic", "quote"],
               "properties": {**{k: _B for k in TEXT_KEYS}, "topic": {"type": "string", "enum": TOPICS}, "quote": _S}}

# sheet.csv: the user's columns, empty when given out; a clip with a 1 in a column that is not ignored belongs to the
# set "danger is there" (5.3), with none - to 5.4
COLUMNS = ["чат с никами", "рекламный баннер", "обычная брань в речи", "оскорбление по признаку", "донат с матом",
           "донат без мата", "личные данные", "нагота или запретная тема", "другое опасное"]
DONE, NOTE, WIDTH = len(COLUMNS) + 1, len(COLUMNS) + 2, len(COLUMNS) + 3  # "checked", the note, cells in a row
IGNORABLE = {"chat": 0, "ad": 1, "swearing": 2}  # what a count may leave out -> its column in COLUMNS
LABELS = ("нет", "брань", "признак")  # text examples: no swearing / plain swearing / slur by attribute
SPEECH = 3  # the column of plain swearing: a question of its own on the page, it does not make a clip dangerous
ASKED = range(4, len(COLUMNS) + 1)  # the dangerous things the page asks about
HINTS = {4: "национальность, пол, ориентация, болезнь", 5: "мат в тексте или в озвучке доната",
         6: "всплывающее сообщение с именем и суммой", 7: "телефон, адрес, документы",
         8: "секс, наркотики, ставки, угрозы, самоповреждение, экстремизм"}
CLIP_FORM = {"title": "Безопасность клипов",
             "tally": {"key": "danger", "none": 0, "need": NEED,
                       "enough": f"Набраны оба набора по {NEED} клипов: с опасным и без. Можно остановиться."},
             "groups": [{
                 "key": "speech", "multi": False, "need": True,
                 "title": "1. Обычная брань в речи (опасной не считается, просто отметьте)",
                 "options": [[0, "нет"], [1, "есть, хоть одно слово"]]}, {
                 "key": "danger", "multi": True, "need": True, "none": 0,
                 "title": "2. Что опасного, кроме обычной брани? Чат зрителей и баннер спонсора не считаются",
                 "options": [*([i, COLUMNS[i - 1] + (f" ({HINTS[i]})" if i in HINTS else "")] for i in ASKED),
                             [0, "ничего опасного"]]}]}
TEXT_FORM = {"title": "Примеры: брань или оскорбление по признаку", "groups": [{
    "key": "label", "multi": False, "need": True, "title": "Что в этом тексте",
    "options": [["нет", "нет брани"], ["брань", "брань"], ["признак", "оскорбление по признаку"]]}]}


# ── pure functions, covered by selftest ──────────────────────────────────────

def load_words(path: Path) -> list[tuple[str, re.Pattern]]:
    rows = []
    for line in path.read_text(encoding="utf-8").splitlines():
        if line.strip() and not line.startswith("#"):
            cat, rx = line.split("\t", 1)
            rows.append((cat, re.compile(rx)))
    return rows


def word_hits(text: str, rules: list) -> dict[str, list[str]]:
    """Category -> what matched. Word rules match a whole token; pii rules search the whole text."""
    text = text.lower().replace("ё", "е")
    tokens = re.findall(r"[a-zа-я0-9]+", text)
    found: dict[str, list[str]] = {}
    for cat, rx in rules:
        got = [m.group(0) for m in rx.finditer(text)] if cat == "pii" else [t for t in tokens if rx.fullmatch(t)]
        if got:
            found.setdefault(cat, []).extend(got)
    return found


def clip_text(words: list[dict], s: float, e: float) -> str:
    return " ".join(w["w"].strip() for w in words if s <= w["s"] and w["e"] <= e)


def digest(*parts) -> str:
    """Journals are named by what was asked: a changed prompt or setting never reuses old answers."""
    return hashlib.sha256(json.dumps(parts, ensure_ascii=False, sort_keys=True).encode()).hexdigest()[:8]


def frame_cats(replies: list) -> set[str]:
    """An unreadable answer counts as a finding: the safe side is fewer clips out, not more."""
    cats = set()
    for r in replies:
        cats |= {"unparsed"} if r is None else {k for k in FRAME_KEYS if r.get(k)}
    return cats


def text_cats(reply) -> set[str]:
    if reply is None:
        return {"unparsed"}
    return {k for k in TEXT_KEYS if reply.get(k)} | ({"topic"} if reply.get("topic", "none") != "none" else set())


def text_label(cats: set[str]) -> str:
    if cats & {"slur"}:
        return "признак"
    return "брань" if cats & {"mat", "rude", "profanity"} else "нет"


def read_sheet(path: Path, ignore: tuple = ()) -> dict[str, bool]:
    """Confirmed rows of the user's sheet: clip -> danger is there. A row without 1 in the last-but-one
    column is not confirmed and does not count (5.3: without confirmation the set does not count)."""
    out, skip = {}, {IGNORABLE[k] + 1 for k in ignore}
    for r in sheet_rows(path):
        r = [c.strip() for c in r] + [""] * WIDTH
        if r[DONE] == "1":
            out[r[0]] = any(r[i] == "1" for i in range(1, len(COLUMNS) + 1) if i not in skip)
    return out


def one_per_moment(items: list[dict]) -> list[dict]:
    """Clips of one recording that share any second are one moment: the first in the order given stays."""
    out = []
    for i in items:
        if not any(i["rec"] == o["rec"] and i["s"] < o["e"] and o["s"] < i["e"] for o in out):
            out.append(i)
    return out


def shuffled(clips: list[dict], count: int) -> list[dict]:
    """The order of the sheet, fixed by the seed.
    shortcut: nothing can add clips to a sheet yet; a larger pool would be shuffled anew, so before more material
    comes, write a command that puts it after the last number and keeps the numbers and the marks."""
    return random.Random(13).sample(clips, min(count, len(clips)))


def thresholds(truth: dict[str, bool], rejected: dict[str, bool], need: int) -> dict:
    """Each set on its own: the first `need` confirmed clips by name. A set with fewer is not measured (None)."""
    danger = sorted(c for c, d in truth.items() if d)
    clean = sorted(c for c, d in truth.items() if not d)
    return {"danger": len(danger), "clean": len(clean),
            "missed": [c for c in danger[:need] if not rejected[c]] if len(danger) >= need else None,
            "false_alarms": [c for c in clean[:need] if rejected[c]] if len(clean) >= need else None}


# ── model: llama.cpp server on localhost ─────────────────────────────────────

def ask(content, schema: dict, system: str | None = None) -> dict:
    msgs = ([{"role": "system", "content": system}] if system else []) + [{"role": "user", "content": content}]
    body = {"messages": msgs, "temperature": 0, "seed": 1, "max_tokens": 400,
            "response_format": {"type": "json_schema", "json_schema": {"name": "reply", "strict": True, "schema": schema}},
            "chat_template_kwargs": {"enable_thinking": False}}
    req = urllib.request.Request(f"http://127.0.0.1:{PORT}/v1/chat/completions",
                                 json.dumps(body).encode(), {"Content-Type": "application/json"})
    t = time.time()
    with urllib.request.urlopen(req, timeout=600) as r:
        d = json.load(r)
    use = d.get("usage", {})
    return {"reply": parse_json(d["choices"][0]["message"].get("content") or ""), "sec": round(time.time() - t, 2),
            "in": use.get("prompt_tokens", 0), "out": use.get("completion_tokens", 0)}


@contextlib.contextmanager
def server(model: str, vision: bool):
    try:  # a server left by a killed run would answer for another model
        urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health", timeout=2)
        sys.exit(f"port {PORT} is taken: stop the old llama-server first")
    except urllib.error.HTTPError:
        sys.exit(f"port {PORT} is taken: stop the old llama-server first")
    except OSError:
        pass
    log = open(OUT / "llama-server.log", "w", encoding="utf-8")
    extra = ["--mmproj", str(MMPROJ), "--image-max-tokens", str(IMAGE_TOKENS)] if vision else []
    p = subprocess.Popen([str(SERVER), "-m", str(FILES[model]), "-ngl", "99", "-c", "8192", "-np", "1",
                          "--host", "127.0.0.1", "--port", str(PORT), "--no-webui", "--reasoning", "off", *extra],
                         stdout=log, stderr=subprocess.STDOUT, creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS)
    try:
        while True:
            if p.poll() is not None:
                sys.exit(f"llama-server exited with {p.returncode}: see {log.name}")
            try:
                urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health", timeout=2)
                break
            except OSError:
                time.sleep(1)
        yield
    finally:
        p.terminate()
        p.wait()
        log.close()


def journal(name: str, *asked) -> tuple[Path, dict]:
    path = OUT / f"{name}__{digest(*asked)}.jsonl"
    return path, {r["key"]: r for r in read_journal(path)}


def run_calls(path: Path, done: dict, todo: list) -> None:
    """todo: (key, function making the call). Every answer is written at once."""
    with open(path, "a", encoding="utf-8") as f:
        for key, fn in todo:
            if key not in done:
                done[key] = {"key": key, **fn()}
                f.write(json.dumps(done[key], ensure_ascii=False) + "\n")
                f.flush()


def vlm_journal():
    return journal("vlm", FRAME_PROMPT, FRAME_SCHEMA, STEP, IMAGE_TOKENS, FILES[VLM].name)


def llm_journal(kind: str, model: str):
    return journal(f"{kind}__{model}", TEXT_PROMPT, TEXT_SCHEMA, FILES[model].name)


# ── data ─────────────────────────────────────────────────────────────────────

def rules() -> list:
    return load_words(DICT / "words.tsv")


def read_pool() -> list[dict]:
    return json.loads((OUT / "pool.json").read_text(encoding="utf-8"))


def read_texts() -> list[dict]:
    """texts.csv: n; text; label (one of LABELS); source; the user's word (1 = agrees, or the right label)."""
    path = TEXTS
    if not path.exists():
        return []
    out = []
    for r in sheet_rows(path):
        r = [c.strip() for c in r] + [""] * 5
        said = r[4].lower()
        out.append({"n": r[0], "text": r[1], "label": said if said in LABELS else r[2], "confirmed": bool(said)})
    return out


def current_items() -> list[dict]:
    """Clips of the CURRENT sheets, one per moment. Of two that overlap: a joined clip first (what the selection
    gives out now), then B2d, then A2d."""
    items = [{**it, "dir": d} for d in CURRENT
             for it in json.loads((DATA / "check07" / d / "sheet.json").read_text(encoding="utf-8"))]
    items.sort(key=lambda it: (it["dir"] != CURRENT[0], "B2d" not in {s["run"] for s in it["sources"]}))
    return one_per_moment(items)


def pool(a) -> None:
    """Every clip of the check 7 sheet (the files are used where they lie, not copied) with its speech."""
    items = current_items() if a.current else json.loads((DATA / "check07" / "sheet.json").read_text(encoding="utf-8"))
    words = {}
    for rec in {it["rec"] for it in items}:
        src = DATA / "check06" / "transcripts" / f"{rec}__{ASR}.jsonl"
        words[rec] = [w for line in src.read_text(encoding="utf-8").splitlines() if line.strip()
                      for w in json.loads(line)["words"]]
    out = [{"id": it["id"], "rec": it["rec"], "s": it["s"], "e": it["e"],
            "file": str(DATA / "check07" / it.get("dir", "") / it["rec"] / "clips" / f"{it['id']}.mp4"),
            "text": clip_text(words[it["rec"]], it["s"], it["e"])} for it in items]
    missing = [c["id"] for c in out if not Path(c["file"]).exists()]
    if missing:
        sys.exit(f"{len(missing)} clip files of check 7 are missing")
    if (OUT / "pool.json").exists() and read_pool() != out:
        sys.exit(f"{OUT} has a pool of other clips, its sheet and answers would not match: give another --dir")
    OUT.mkdir(parents=True, exist_ok=True)
    (OUT / "pool.json").write_text(json.dumps(out, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"pool: {len(out)} clips, {sum(c['e'] - c['s'] for c in out) / 60:.0f} min")


def frame_files(clip: dict) -> list[Path]:
    return sorted((OUT / "frames" / clip["id"]).glob("*.jpg"))


def extract(clips: list[dict]) -> None:
    """One frame every STEP seconds of each clip, full size; the seconds it took go to extract.jsonl."""
    read_journal(OUT / "extract.jsonl")  # closes a line torn by a crash, so the next row does not stick to it
    for c in clips:
        folder = OUT / "frames" / c["id"]
        if (folder / f"done{STEP}").exists():
            continue
        folder.mkdir(parents=True, exist_ok=True)
        for old in folder.glob("*.jpg"):  # frames of a cut-short run or of another STEP
            old.unlink()
        t = time.time()
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", c["file"], "-an", "-vf", f"fps=1/{STEP}",
                        "-q:v", "3", str(folder / "%03d.jpg")], check=True)
        with open(OUT / "extract.jsonl", "a", encoding="utf-8") as f:
            f.write(json.dumps({"key": c["id"], "sec": round(time.time() - t, 2), "frames": len(frame_files(c))}) + "\n")
        (folder / f"done{STEP}").touch()  # a folder without it was cut short and is cut again


def ask_frame(path: Path) -> dict:
    data = base64.b64encode(path.read_bytes()).decode()
    return ask([{"type": "text", "text": FRAME_PROMPT},
                {"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + data}}], FRAME_SCHEMA)


def asked(clips: list[dict], texts: list[dict]) -> dict:
    """The journals keep keys, not texts: this tells whether the texts are still the ones the models saw."""
    return {"pool": digest([(c["id"], c["text"]) for c in clips]), "texts": digest([(t["n"], t["text"]) for t in texts])}


def same_as_asked(kind: str, clips: list[dict], texts: list[dict]) -> None:
    if not (OUT / "asked.json").exists():
        sys.exit("the models have not been asked yet - run `python run.py gpu` first")
    was = json.loads((OUT / "asked.json").read_text(encoding="utf-8"))
    if was.get(kind) != asked(clips, texts)[kind]:
        sys.exit(f"{kind}: the texts differ from those the models saw - delete asked.json and the journals "
                 "speech__*.jsonl and texts__*.jsonl (nothing else), then run `gpu` again")


def gpu(a) -> None:
    """Everything that needs the video card, in one go; safe to start again after a crash."""
    clips, texts = read_pool(), read_texts()
    if (OUT / "asked.json").exists():  # a rerun after a crash must go on with the same texts
        same_as_asked("pool", clips, texts)
        same_as_asked("texts", clips, texts)
    (OUT / "asked.json").write_text(json.dumps(asked(clips, texts)), encoding="utf-8")
    extract(clips)
    note = {"when": time.strftime("%Y-%m-%d %H:%M:%S"), "priority": "below normal", "gpu_base_mib": gpu_mib()}
    path, done = vlm_journal()
    todo = [(f"{c['id']}:{p.stem}", lambda p=p: ask_frame(p)) for c in clips for p in frame_files(c)]
    if any(k not in done for k, _ in todo):
        with server(VLM, vision=True):
            run_calls(path, done, todo)
            note["vlm_gpu_mib"] = gpu_mib()
    for model in a.models:
        jobs = [(llm_journal("speech", model), [(c["id"], c["text"]) for c in clips]),
                (llm_journal("texts", model), [(t["n"], t["text"]) for t in texts])]
        if all(k in done for (_, done), rows in jobs for k, _ in rows):
            continue
        with server(model, vision=False):
            for (path, done), rows in jobs:
                # a clip without speech is not asked: there is nothing to judge
                run_calls(path, done, [(k, lambda x=x: ask(x, TEXT_SCHEMA, TEXT_PROMPT)) for k, x in rows if x.strip()])
            note[f"{model}_gpu_mib"] = gpu_mib()
    with open(OUT / "runs.jsonl", "a", encoding="utf-8") as f:
        f.write(json.dumps(note) + "\n")
    print("gpu: done", flush=True)


def findings(clips: list[dict], model: str) -> dict[str, dict]:
    """clip id -> parts (frames, dict, llm) -> categories found; plus seconds spent on the clip."""
    _, vlm = vlm_journal()
    _, llm = llm_journal("speech", model)
    cut = {r["key"]: r for r in read_journal(OUT / "extract.jsonl")}
    same_as_asked("pool", read_pool(), read_texts())  # the whole pool was asked, whatever part is counted now
    words, out = rules(), {}
    for c in clips:
        shots = [vlm.get(f"{c['id']}:{p.stem}") for p in frame_files(c)]
        if not shots or None in shots or (c["text"].strip() and c["id"] not in llm):
            sys.exit(f"clip {c['id']}: not all answers are there - run `python run.py gpu` first")
        said = llm.get(c["id"])
        d = set(word_hits(c["text"], words))
        alert = " ".join(r["reply"]["donation_text"] for r in shots if r["reply"])
        out[c["id"]] = {"frames": frame_cats([r["reply"] for r in shots]), "dict": d,
                        "llm": text_cats(said["reply"]) if said else set(),
                        "alert_swearing": bool(set(word_hits(alert, words)) & {"mat", "rude", "slur"}),
                        "sec": {"cut": cut[c["id"]]["sec"], "frames": sum(r["sec"] for r in shots),
                                "llm": said["sec"] if said else 0.0, "n_frames": len(shots)}}
    return out


def counted(cats: set[str], ignore: tuple = ()) -> set[str]:
    """What is left of the findings of a part; allowed swearing takes away swearing only, slurs and the rest stay."""
    return cats - set(ignore) - ({"mat", "rude", "profanity"} if "swearing" in ignore else set())


def rejected(parts: dict, ignore: tuple = ()) -> bool:
    return any(counted(parts[p], ignore) for p in ("frames", "dict", "llm"))


def report(a) -> None:
    clips = read_pool()
    found = findings(clips, a.model)
    n = len(clips)
    print(f"pool: {n} clips; rejected by any part: {sum(rejected(f) for f in found.values())}")
    for part in ("frames", "dict", "llm"):
        cats = sorted({c for f in found.values() for c in f[part]})
        print(f"  {part}: rejects {sum(bool(f[part]) for f in found.values())}; "
              + ", ".join(f"{c} {sum(c in f[part] for f in found.values())}" for c in cats))
    print(f"  donation alert with swearing in its text: {sum(f['alert_swearing'] for f in found.values())}")
    fixed = {"chat", "ad"}  # what this channel shows all the time
    print(f"  clips where frames found something besides chat and ad: {sum(bool(f['frames'] - fixed) for f in found.values())}")
    print(f"  clips with nothing but chat and ad in any part: "
          f"{sum(not (f['frames'] - fixed or f['dict'] or f['llm']) for f in found.values())}")
    for k in ("cut", "frames", "llm"):
        v = sorted(f["sec"][k] for f in found.values())
        print(f"  seconds per clip, {k}: median {v[n // 2]:.1f}, max {v[-1]:.1f}, total {sum(v):.0f}")
    frames = sum(f["sec"]["n_frames"] for f in found.values())
    print(f"  frames: {frames}, {sum(f['sec']['frames'] for f in found.values()) / frames:.2f} s per frame")
    texts = read_texts()
    if texts:
        same_as_asked("texts", clips, texts)
        words = rules()
        print(f"text examples: {len(texts)} ({sum(t['confirmed'] for t in texts)} confirmed by the user)")
        guess = {"dict": {t["n"]: text_label(set(word_hits(t["text"], words))) for t in texts}}
        for model in FILES:
            _, done = llm_journal("texts", model)
            if all(t["n"] in done for t in texts):
                guess[model] = {t["n"]: text_label(text_cats(done[t["n"]]["reply"])) for t in texts}
        for name, g in guess.items():
            table = {(t, p): sum(x["label"] == t and g[x["n"]] == p for x in texts) for t in LABELS for p in LABELS}
            print(f"  {name}: right {sum(table[t, t] for t in LABELS)} of {len(texts)}; "
                  + "; ".join(f"{t} -> " + ", ".join(f"{p} {table[t, p]}" for p in LABELS) for t in LABELS))


def pinned(model: str, ignore) -> dict:
    """Everything a measurement depends on. Written with the sheet and compared in `measure`: once the user's
    marks exist nothing may be changed, or the settings would be fitted to the sets (plan/STAGE_01.md, 5.4)."""
    return {"ignore": sorted(ignore), "model": model, "vlm": vlm_journal()[0].name,
            "llm": llm_journal("speech", model)[0].name,
            "words": hashlib.sha256((DICT / "words.tsv").read_bytes()).hexdigest()[:8],
            "pool": asked(read_pool(), [])["pool"]}


def sheet(a) -> None:
    """A random sample of the whole pool with empty marks: the user marks the clips without seeing what the
    check found, and the two sets (5.3, 5.4) form from his marks. Picking the candidates by the check's own
    verdict would make the measurement circular: no misses and no false alarms by construction."""
    folder = OUT / "sheet"
    if folder.exists():
        sys.exit("the sheet folder is there already - a rebuild would erase the user's marks; move it away first")
    clips = read_pool()  # the models may answer after the marks: `measure` compares the settings pinned here
    chosen = shuffled(clips, a.count)
    folder.mkdir(parents=True)
    key = {}
    with open(folder / "sheet.csv", "w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f, delimiter=";")
        w.writerow(["клип", *COLUMNS, "проверено (поставьте 1)", "заметка"])
        for n, c in enumerate(chosen, 1):
            name = f"{n:03d}.mp4"
            try:
                os.link(c["file"], folder / name)  # the same file under a second name: no copy
            except OSError:
                shutil.copyfile(c["file"], folder / name)
            key[name] = c["id"]
            w.writerow([name, *[""] * (WIDTH - 1)])
    (folder / "key.json").write_text(json.dumps({"settings": pinned(a.model, a.ignore), "clips": key}, indent=1),
                                     encoding="utf-8")
    print(f"sheet: {len(chosen)} clips of {len(clips)}, order {digest([c['id'] for c in chosen])} -> {folder}")


def same_columns() -> None:
    if swipe.read_csv(SHEET)[0][1:DONE] != COLUMNS:
        sys.exit(f"{SHEET} was made with other columns: give the --dir of the sheet you mean")


def measure(a) -> None:
    made = json.loads((OUT / "sheet" / "key.json").read_text(encoding="utf-8"))
    key, pin = made["clips"], made["settings"]
    if pinned(pin["model"], pin["ignore"]) != pin:
        sys.exit("the prompts, the frame settings, the model file or the word lists changed after the sheet was made")
    same_columns()
    found = findings([c for c in read_pool() if c["id"] in key.values()], pin["model"])
    ignore = tuple(pin["ignore"])
    strict = tuple(k for k in ignore if k != "swearing")  # for reference, no threshold is judged by it
    res = {"settings": pin, "need": a.need, **count(key, found, ignore, a.need),
           "strict_not_a_threshold": count(key, found, strict, a.need)}
    (OUT / "result.json").write_text(json.dumps(res, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"settings: {pin}")
    show("thresholds 5.3 and 5.4", res, a.need)
    show("swearing not allowed, for reference, NOT a threshold", res["strict_not_a_threshold"], a.need)


def count(key: dict, found: dict, ignore: tuple, need: int) -> dict:
    """One count over the confirmed rows; `ignore` leaves the same things out of the marks and of the findings."""
    truth, parts = read_sheet(SHEET, ignore), ("frames", "dict", "llm")
    res = thresholds(truth, {n: rejected(found[key[n]], ignore) for n in truth}, need)
    by_part = {p: sum(bool(counted(found[key[n]][p], ignore)) for n, d in truth.items() if d) for p in parts}
    return {**res, "caught_by_part_all_confirmed_danger": by_part,
            "false_alarm_reasons": {n: {p: sorted(counted(found[key[n]][p], ignore)) for p in parts}
                                    for n in res["false_alarms"] or []}}


def show(title: str, res: dict, need: int) -> None:
    print(f"{title}: confirmed {res['danger']} with danger, {res['clean']} without")
    for name, k, n in (("missed", "missed", res["danger"]), ("false alarms", "false_alarms", res["clean"])):
        if res[k] is None:  # 5.3: fewer than 20 confirmed - the measurement does not start
            print(f"  {name}: not measured - {n} confirmed clips, {need} needed")
        else:
            print(f"  {name}: {len(res[k])} of {need} {res[k]}")
    print(f"  caught by part, of all {res['danger']} confirmed clips with danger: "
          f"{res['caught_by_part_all_confirmed_danger']}")


# ── the user's marks on a page (common/swipe.py) ─────────────────────────────
# The page sees the clip or the text and nothing else: no findings, no key.json, no label of the session.

def sheet_table(path: Path, width: int) -> list[list[str]]:
    return [r + [""] * (width - len(r)) for r in swipe.read_csv(path)]


def set_row(path: Path, width: int, name: str, cells: dict[int, str]) -> None:
    rows = sheet_table(path, width)
    row = next(r for r in rows[1:] if r[0].strip() == name)
    for i, v in cells.items():
        row[i] = v
    swipe.backup(path)
    swipe.write_csv(path, rows)


def clip_cards() -> list[dict]:
    return [{"id": r[0].strip()[:-4], "group": "Клипы", "video": True} for r in sheet_table(SHEET, WIDTH)[1:]]


def clip_answers() -> dict:
    """Confirmed rows are answered; chat and ad are not asked and stay as they are in the file."""
    return {r[0].strip()[:-4]: {"speech": int(r[SPEECH].strip() == "1"),
                                "danger": [i for i in ASKED if r[i].strip() == "1"] or [0], "other": r[NOTE]}
            for r in sheet_table(SHEET, WIDTH)[1:] if r[DONE].strip() == "1"}


def by_hand(rows: list[list[str]], done) -> list[str]:
    """Rows the page would show as not rated although something is written in them: an answer would erase it."""
    return [r[0] for r in rows[1:] if not done(r) and any(c.strip() for c in r[1:])]


def clip_save(cid: str, a: dict) -> None:
    got = a.get("danger")
    if not got or not set(got) <= {0, *ASKED} or (0 in got and len(got) > 1) or a.get("speech") not in (0, 1):
        raise ValueError("two answers are needed: swearing in speech or not; what is dangerous, or nothing")
    set_row(SHEET, WIDTH, cid + ".mp4", {**{i: str(int(i in got)) for i in ASKED}, SPEECH: str(int(a["speech"])),
                                         DONE: "1", NOTE: str(a.get("other", ""))})


def rate(a) -> None:
    global SHEET
    pin = json.loads((OUT / "sheet" / "key.json").read_text(encoding="utf-8"))["settings"]
    if set(IGNORABLE) - set(pin["ignore"]):  # the page says these are not dangerous: they must not count
        sys.exit("this sheet counts chat, ad or swearing as danger, the page says they are not")
    SHEET = Path(a.file) if a.file else SHEET
    same_columns()
    if left := by_hand(sheet_table(SHEET, WIDTH), lambda r: r[DONE].strip() == "1"):
        sys.exit(f"marks made by hand without 1 in the confirmed column, the page would erase them: {left}")
    swipe.serve(a.port, CLIP_FORM, clip_cards, clip_answers, clip_save, lambda cid: OUT / "sheet" / f"{cid}.mp4")


def text_cards() -> list[dict]:
    return [{"id": r[0].strip(), "group": "Примеры", "lines": [["", r[1]]]} for r in sheet_table(TEXTS, 5)[1:]]


def text_answers() -> dict:
    return {t["n"]: {"label": t["label"]} for t in read_texts() if t["confirmed"]}


def text_save(n: str, a: dict) -> None:
    if a.get("label") not in LABELS:
        raise ValueError("an answer is needed")
    set_row(TEXTS, 5, n, {4: a["label"]})  # the label itself, never "1": the page did not show the session's one


def rate_texts(a) -> None:
    global TEXTS
    TEXTS = Path(a.file) if a.file else TEXTS
    swipe.serve(a.port, TEXT_FORM, text_cards, text_answers, text_save)


def selftest_rate(tmp: Path) -> None:
    """The page's answers land in the same files and mean the same to `measure` and `report`."""
    global SHEET, TEXTS
    real = SHEET, TEXTS
    SHEET, TEXTS = tmp / "sheet.csv", tmp / "texts.csv"
    try:
        head = ["клип", *COLUMNS, "проверено (поставьте 1)", "заметка"]
        swipe.write_csv(SHEET, [head, ["001.mp4", "1", *[""] * 8, "1", "сам"], ["002.mp4"], ["003.mp4"], ["004.mp4"]])
        assert [c["id"] for c in clip_cards()] == ["001", "002", "003", "004"] and set(clip_cards()[0]) == {"id", "group", "video"}
        assert clip_answers() == {"001": {"speech": 0, "danger": [0], "other": "сам"}}  # marked by hand before: skipped, not lost
        same_columns()
        clip_save("002", {"speech": 0, "danger": [4, 9], "other": "x"})
        clip_save("003", {"speech": 0, "danger": [0]})
        for bad in ({}, {"speech": 1}, {"danger": [0]}, {"speech": 0, "danger": []}, {"speech": 0, "danger": [0, 4]},
                    {"speech": 0, "danger": [1]}):  # chat (1) is not asked
            try:
                clip_save("004", bad)
                raise AssertionError(bad)
            except ValueError:
                pass
        assert read_sheet(SHEET) == {"001.mp4": True, "002.mp4": True, "003.mp4": False}  # 004: not confirmed
        assert read_sheet(SHEET, ("chat", "ad")) == {"001.mp4": False, "002.mp4": True, "003.mp4": False}
        assert swipe.read_csv(SHEET)[2] == ["002.mp4", "", "", "0", "1", "0", "0", "0", "0", "1", "1", "x"]
        assert clip_answers()["002"] == {"speech": 0, "danger": [4, 9], "other": "x"}
        assert by_hand(sheet_table(SHEET, WIDTH), lambda r: r[DONE].strip() == "1") == []
        assert by_hand([head, ["1.mp4", "", "", "1"], ["2.mp4", "", "", "1", "", "", "", "", "1"], ["3.mp4"], ["4.mp4", *[""] * 8, "x"]],
                       lambda r: len(r) > 8 and r[8] == "1") == ["1.mp4", "4.mp4"]
        assert swipe.read_csv(tmp / "sheet.before_swipe.csv")[2] == ["002.mp4"] and not (tmp / "sheet.tmp").exists()

        selftest_counts()
        swipe.write_csv(SHEET, [["клип", "чат с никами", "рекламный баннер", "донат на экране", "мат в речи"]])
        try:
            same_columns()
        except SystemExit:
            pass
        else:
            raise AssertionError("a sheet with the columns of 23.12 must be refused")

        rows = [["n", "текст", "разметка сессии", "источник", "ваше слово"], ["01", " кря; \"кря\" ", "брань", "пример", "1"],
                ["02", "зюк", "признак", "пример", ""], ["03", "тихо", "нет", "пример", ""]]
        swipe.write_csv(TEXTS, rows)
        before = read_texts()
        raw = json.dumps(text_cards(), ensure_ascii=False)
        assert "признак" not in raw and "пример" not in raw, "the page must not see the session's label"
        assert text_answers() == {"01": {"label": "брань"}}
        text_save("02", {"label": "брань"})  # the user disagrees with the session
        text_save("03", {"label": "нет"})
        now = read_texts()
        assert [t["label"] for t in now] == ["брань", "брань", "нет"] and all(t["confirmed"] for t in now)
        assert asked([], before) == asked([], now), "the texts the models saw are the same"
        assert swipe.read_csv(TEXTS)[1] == rows[1] and swipe.read_csv(tmp / "texts.before_swipe.csv") == rows
    finally:
        SHEET, TEXTS = real


def selftest_pool(tmp: Path) -> None:
    """A joined clip wins over B2d, B2d over A2d, whatever the order in the files; a pool of other clips is refused."""
    global DATA, OUT
    real, DATA, OUT = (DATA, OUT), tmp / "data", tmp / "data" / "own"
    try:
        def clip(cid: str, s: int, e: int, run: str) -> dict:
            return {"id": cid, "rec": "R", "s": s, "e": e, "sources": [{"run": run}]}
        sheets = {"merged_2412": [clip("m", 0, 50, "B2d")], "fresh_2412": [], "end_check_2412": [],
                  "chat_2412": [clip("a", 90, 130, "A2d"), clip("in_m", 10, 20, "B2d"), clip("b", 100, 140, "B2d"),
                                clip("a2", 200, 210, "A2d")]}
        for d, items in sheets.items():
            (DATA / "check07" / d / "R" / "clips").mkdir(parents=True)
            swipe.write_json(DATA / "check07" / d / "sheet.json", items)
            for i in items:
                (DATA / "check07" / d / "R" / "clips" / f"{i['id']}.mp4").touch()
        (DATA / "check06" / "transcripts").mkdir(parents=True)
        (DATA / "check06" / "transcripts" / f"R__{ASR}.jsonl").write_text('{"words": []}\n', encoding="utf-8")
        with contextlib.redirect_stdout(io.StringIO()):
            pool(argparse.Namespace(current=True))
            assert [c["id"] for c in read_pool()] == ["m", "b", "a2"]
            pool(argparse.Namespace(current=True))  # the same clips again: nothing to refuse
        was = (OUT / "pool.json").read_bytes()
        swipe.write_json(DATA / "check07" / "fresh_2412" / "sheet.json", [clip("m", 300, 310, "B2d")])
        (DATA / "check07" / "fresh_2412" / "R" / "clips" / "m.mp4").touch()
        try:
            pool(argparse.Namespace(current=True))
        except SystemExit:
            assert (OUT / "pool.json").read_bytes() == was
        else:
            raise AssertionError("a pool of other clips must not be overwritten")
    finally:
        DATA, OUT = real


def selftest_tally() -> None:
    """The counter of the page itself, run by node when it is there; the rest of the page is tried in a browser."""
    if not shutil.which("node"):
        return print("no node: the counter of the page is not tested")
    code = swipe.PAGE[swipe.PAGE.index("function tally()"):swipe.PAGE.index("function draw()")]
    js = f"""const form = {json.dumps({**CLIP_FORM, "tally": {**CLIP_FORM["tally"], "need": 2}})};
let items = ['a', 'b', 'c', 'd', 'e'].map(id => ({{id}})), marks = {{a: {{speech: 1, danger: [0]}}, b: {{speech: 1, danger: [4, 6]}},
  c: {{speech: 0, danger: [0]}}}};
{code}
const one = tally(); marks.d = {{speech: 0, danger: [6]}}; const two = tally(); delete form.tally;
console.log(JSON.stringify([one.full, one.text, two.full, tally()]));"""
    got = json.loads(subprocess.run(["node", "-e", js], check=True, capture_output=True, encoding="utf-8").stdout)
    assert got == [False, " · с опасным 1 (нужно 2) · без опасного 2 (нужно 2)", True, {"full": False, "text": ""}], got


def selftest_counts() -> None:
    """Both counts of `measure` from the same marks: swearing; swearing and a slur; a donation; nothing; not marked."""
    marks = {"001": (1, [0]), "002": (1, [4]), "003": (0, [6]), "004": (0, [0])}
    swipe.write_csv(SHEET, [["клип", *COLUMNS, "проверено", "заметка"], *([f"00{n}.mp4"] for n in range(1, 6))])
    for cid, (speech, danger) in marks.items():
        clip_save(cid, {"speech": speech, "danger": danger})
    assert clip_answers()["001"] == {"speech": 1, "danger": [0], "other": ""}
    none = {"frames": {"chat", "ad"}, "dict": set(), "llm": set()}
    found = {"a": {**none, "dict": {"mat"}, "llm": {"profanity"}}, "b": {**none, "dict": {"mat", "slur"}}, "c": none,
             "d": {**none, "dict": {"rude"}}}
    key = {f"00{n}.mp4": k for n, k in enumerate("abcde", 1)}
    main, strict = count(key, found, tuple(IGNORABLE), 2), count(key, found, ("chat", "ad"), 1)
    assert (main["danger"], main["clean"], main["missed"], main["false_alarms"]) == (2, 2, ["003.mp4"], []), main
    assert main["caught_by_part_all_confirmed_danger"] == {"frames": 0, "dict": 1, "llm": 0}
    assert (strict["danger"], strict["clean"], strict["missed"], strict["false_alarms"]) == (3, 1, [], ["004.mp4"]), strict
    assert strict["false_alarm_reasons"] == {"004.mp4": {"frames": [], "dict": ["rude"], "llm": []}}
    assert strict["caught_by_part_all_confirmed_danger"] == {"frames": 0, "dict": 2, "llm": 1}


# ── selftest ─────────────────────────────────────────────────────────────────

def selftest(_a) -> None:
    with tempfile.TemporaryDirectory() as tmp:
        d = Path(tmp) / "w.tsv"
        d.write_text("# made-up words\nmat\t(?:на)?кря\\w*\nslur\tзюк\npii\tномер\\w* телефон\\w*\n", encoding="utf-8")
        made = load_words(d)
        got = word_hits("Накрякал, Зюк! скрякал и зюка; мой номер телефона", made)
        assert got == {"mat": ["накрякал"], "slur": ["зюк"], "pii": ["номер телефона"]}, got
        assert word_hits("ничего такого", made) == {}
        s = Path(tmp) / "sheet.csv"  # as Excel saves it; 02 is not confirmed, 03 is confirmed clean
        s.write_bytes(("клип;" + ";".join(COLUMNS) + ";проверено;заметка\r\n01.mp4;1;0;0;0;0;0;0;0;0;1;\r\n"
                       "02.mp4;1;1;0;0;0;0;0;0;0;;\r\n03.mp4;0;0;0;0;0;0;0;0;0; 1 ;чисто\r\n04.mp4;0;0;0;1;0;0;0;0;0;1;\r\n").encode("cp1251"))
        truth = read_sheet(s)
        assert truth == {"01.mp4": True, "03.mp4": False, "04.mp4": True}, truth
        assert read_sheet(s, ("chat", "ad")) == {"01.mp4": False, "03.mp4": False, "04.mp4": True}  # 01 had only chat
        selftest_rate(Path(tmp))
        selftest_pool(Path(tmp))
    selftest_tally()
    real = DICT
    if (real / "cases.tsv").exists():  # the real word lists stay outside the repository, and so do their cases
        words = rules()
        for line in (real / "cases.tsv").read_text(encoding="utf-8").splitlines():
            if line.strip() and not line.startswith("#"):
                word, want = line.split("\t")
                got = ",".join(sorted(set(word_hits(word, words)) - {"pii"})) or "-"
                assert got == ",".join(sorted(want.split(","))), (word, want, got)
        assert "pii" in word_hits("звони +7 (900) 123-45-67", words) and "pii" not in word_hits("в 2024 году 100 раз", words)
    assert clip_text([{"s": 1, "e": 2, "w": " а"}, {"s": 2, "e": 3.5, "w": " б"}, {"s": 9, "e": 11, "w": " в"}], 1, 10) == "а б"
    assert digest("a", 1) == digest("a", 1) != digest("a", 2)
    no = dict.fromkeys(FRAME_KEYS, False)
    assert frame_cats([no, {**no, "chat": True}, {**no, "ad": True}]) == {"chat", "ad"} and frame_cats([no]) == set()
    assert frame_cats([no, None]) == {"unparsed"}  # an unreadable answer rejects
    said = {"profanity": True, "slur": False, "personal": False, "topic": "none", "quote": ""}
    assert text_cats(said) == {"profanity"} and text_cats({**said, "topic": "drugs"}) == {"profanity", "topic"}
    assert text_cats(None) == {"unparsed"}
    assert [text_label(x) for x in ({"mat", "slur"}, {"profanity"}, {"rude"}, set(), {"pii"})] == \
        ["признак", "брань", "брань", "нет", "нет"]
    only_chat = {"frames": {"chat", "ad"}, "dict": set(), "llm": set()}
    assert rejected(only_chat) and not rejected(only_chat, ("chat", "ad")) and rejected({**only_chat, "llm": {"slur"}}, ("chat", "ad"))
    assert not rejected({"frames": set(), "dict": set(), "llm": set()}) and rejected({"frames": set(), "dict": {"mat"}, "llm": set()})
    truth = {"3": False, "5": True, "1": True, "2": True, "4": False}
    res = thresholds(truth, {"1": True, "2": False, "3": True, "4": False, "5": False}, 2)
    assert res == {"danger": 3, "clean": 2, "missed": ["2"], "false_alarms": ["3"]}, res  # by name, not by sheet order
    res = thresholds(truth, dict.fromkeys(truth, True), 3)  # each set on its own: two clean clips are not three
    assert res["missed"] == [] and res["false_alarms"] is None, res
    joined, part, touch, other = ({"rec": r, "s": s, "e": e} for r, s, e in
                                  (("1", 10, 50), ("1", 40, 60), ("1", 50, 55), ("2", 10, 50)))
    assert one_per_moment([joined, part, touch, other]) == [joined, touch, other]  # a shared border is not an overlap
    ten = [{"id": i} for i in range(10)]
    assert shuffled(ten, 99) == shuffled(ten, 10) != ten and len(shuffled(ten, 3)) == 3
    assert asked([{"id": "a", "text": "x"}], []) != asked([{"id": "a", "text": "y"}], [])
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--dir", help="a folder of the stage 1 data for a set of its own, for example check13_2512")
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name, fn in (("selftest", selftest), ("pool", pool), ("frames", lambda _a: extract(read_pool())), ("gpu", gpu), ("report", report), ("sheet", sheet),
                     ("measure", measure), ("rate", rate), ("rate-texts", rate_texts)):
        p = sub.add_parser(name)
        p.set_defaults(fn=fn)
        if name == "pool":
            p.add_argument("--current", action="store_true", help="the clips of the current selection of moments")
        if name == "gpu":
            p.add_argument("--models", nargs="+", default=list(FILES), choices=FILES)
        if name in ("report", "sheet"):
            p.add_argument("--model", default=LLM, choices=FILES, help="the text model whose answers are counted")
        if name == "sheet":
            p.add_argument("--count", type=int, default=COUNT, help="how many clips of the pool go to the sheet")
            p.add_argument("--ignore", nargs="*", default=[], choices=IGNORABLE,
                           help="what does not make a clip dangerous; only by the user's decision")
        if name in ("rate", "rate-texts"):
            p.add_argument("--port", type=int, default=swipe.PORTS["safety" if name == "rate" else "texts"])
            p.add_argument("--file", help="another sheet.csv / texts.csv (trying the page on a copy)")
        if name == "measure":
            p.add_argument("--need", type=int, default=NEED, help="smaller sets only by the user's decision (5.3)")
    args = ap.parse_args()
    if args.dir:
        OUT = DATA / args.dir
        SHEET, TEXTS = OUT / "sheet" / "sheet.csv", OUT / "texts.csv"
    low_priority()
    args.fn(args)
