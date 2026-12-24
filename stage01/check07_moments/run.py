"""Check 7: moments by a local language model in two passes (the OpenShorts scheme,
docs/CONCEPT.md, section 4). Transcript text; the chat as a signal with --chat (run B); no viewer clips.

  python run.py selftest                         windows, reply parsing, borders: no model needed
  python run.py find К1-З3 --model gemma4-12b    both passes on a recording -> data folder
  python run.py find К1-З3 --model qwen3.5-9b --limit 600 --ngl 0     a short piece on the CPU
  python run.py find К1-З3 --model gemma4-12b --dry                    transcript and windows only
  python run.py batch К1-З2 К1-З3 К1-З4 --run A  every candidate; a rerun continues where it stopped
  python run.py find К1-З2 --model qwen3.5-9b --run A2 --card <file> --out <folder>
                                                 the selection of 23.12.2026: the channel card in pass 2,
                                                 results in a folder of their own; --min-len: the lower limit
  python run.py topics <run json> ... --model qwen3.5-9b --out <folder>
                                                 saved runs made before the joining: only the question whether two
                                                 neighbours are about one topic, no selection; the runs stay as they are
  python run.py captions <run json> ... --model qwen3.5-9b --out <folder>
                                                 new captions for the joined clips of saved runs, copies in <folder>
  python run.py voices К1-З5 --out <folder>      who speaks when, for --voices: the model of check 18 on pieces of
                                                 5 minutes, one every STEP seconds -> <folder>/chunks_<recording>__onset0.4

Input: check 6 transcript, one JSON per line: {"s", "e", "text", "words": [{"s", "e", "w", "p"}]};
only the words are used, the lines shown to the model are rebuilt from them. --donations names the file of
the donation probe (check 15, marked/<recording>.jsonl: lines {"s", "e", "text", "speaker"}): the words inside
its "donation" lines go to the model as lines of their own with a label, and the prompts explain them.
--chat names the chat file of check 3: where the viewers wrote much more often than usual the model sees
a line "ЧАТ: ..." of numbers alone; no message and no nickname leaves "chat_bursts".
--voices names the folder made by "voices": the lines are cut where the voice changes and get "ГОЛОС 1:", "ГОЛОС 2:",
numbered anew in every text shown to the model (trial of 24.12.2026, docs/stage01/07_moments.md).
Output: check07/<recording>/<run>__<model>.json - windows with scores, clips
(start, end, score, caption, reason; "parts" - the clips a joined one was made of), seconds and tokens per pass.
"""
import argparse
import bisect
import ctypes
import json
import re
import subprocess
import sys
import time
import tempfile
from collections import Counter
from statistics import median
import urllib.error
import urllib.request
import zlib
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
CONTEXT_PAD = 60  # seconds of transcript added before a window for pass 2
CONTEXT_AFTER = 120  # and after it: a clip that starts late in the window needs room to reach its ending
SHORTLIST = 24  # windows that go to pass 2
MIN_LEN, MAX_LEN = 20, 180  # clip length, seconds (decisions of 20.12.2026 and, the lower limit, 23.12.2026)
JOIN_GAP = 15  # seconds between two clips that become one; preliminary: few examples (07_moments.md, 24.12.2026)
TOP = 10  # clips per recording that go to the user (threshold 5.1)
PARALLEL, SLOT_CTX = 4, 6144  # server slots and tokens per slot; pass 2 with the card is about 4500, with the chat up to 5600
CARD = DATA / "check08" / "channel_К1.md"  # the channel card; only its part above the "---" line goes to a model

PASS1 = """Ты отбираешь моменты из записи стрима для коротких вертикальных клипов.
Тебе дают отрывок расшифровки речи длиной около полутора минут. В начале каждой строки — время \
в секундах от начала записи. Расшифровка сделана автоматически и может содержать ошибки.
Оцени отрывок числом от 0 до 100: досмотрит ли клип из него случайный зритель, который не знает \
стримера и не видел стрим. Главный критерий — заставят ли первые секунды смотреть дальше.
Высокая оценка: смешная или неожиданная реплика, яркая эмоция, законченная история, спор, \
острое мнение, развязка.
Низкая оценка: непонятно без контекста, чтение чата и донатов без реакции стримера, приветствия, \
технические паузы, \
обычный комментарий к игре, «вода».
Ответь только JSON: {"score": число, "reason": "одно короткое предложение"}"""

# the rules of a caption: the same for pass 2 and for "sheet.py recaption" (decisions of 23.12.2026)
CAPTION_RULES = """- Шаблона нет: «[стример] про [тему]» — лишь один из возможных видов. Имя или прозвище стримера в подписи \
необязательно: чаще достаточно назвать саму тему.
- Образцы подписей из карточки показывают только форму: не переписывай их, если клип о другом.
- От третьего лица: о стримере — как о другом человеке, а не от его имени («я», «мы», «мой», «у меня»).
- Без фамилии стримера.
- Без мата и без его пересказа.
- Донаты, которые стример зачитывает, — слова зрителей: не приписывай их стримеру.
- Не выдумывай факты и цифры, которых нет в расшифровке.
- Подпись необязательна: если удачного заголовка нет — верни пустую строку."""

PASS2 = """Ты выбираешь клипы из записи стрима для коротких вертикальных роликов.
Тебе дают отрывок расшифровки речи. В начале каждой строки — [начало–конец] строки в секундах \
от начала записи. Расшифровка сделана автоматически и может содержать ошибки, особенно в именах. \
Если перед расшифровкой дана карточка канала (кто стример, что на стримах, словарик) — по ней пойми, \
о чём речь; сама карточка — не материал для клипа.
Найди в отрывке от 0 до 2 моментов. Клип должен быть понятен случайному зрителю сам по себе: \
начинается с начала мысли, первые секунды цепляют.
Конец клипа важнее всего. Клип заканчивается только тогда, когда мысль, история или шутка завершена \
и прозвучала реакция на неё или итог. Не обрывай на полуслове и перед развязкой: прочитай строки после \
выбранного конца — если там продолжается та же мысль, сдвинь конец дальше. Лучше на 5–10 секунд длиннее, \
чем обрыв. Если развязки в отрывке нет — не бери этот момент.
Длина — от {min_len} секунд до 3 минут: столько, сколько нужно законченному эпизоду. Момент короче \
{min_len} секунд расширь до законченного эпизода: подводка в начале, реакция в конце. Если расширять \
нечем — не бери его. Если достойного момента нет — верни пустой список.
Для каждого клипа:
- start — начало первой строки клипа, end — конец последней строки клипа (числа из меток);
- score — от 0 до 100, насколько клип удержит случайного зрителя;
- caption — подпись к ролику: пара слов (примерно от 2 до 5), которые озаглавливают тему клипа, \
без хэштегов; правила подписи — ниже;
- reason — почему это момент, одно короткое предложение.
Правила подписи:
""" + CAPTION_RULES + """
Ответь только JSON: {{"clips": [{{"start": число, "end": число, "score": число, \
"caption": "...", "reason": "..."}}]}}"""

DONATION_LABEL = "ДОНАТ (текст зрителя, зачитан синтезатором): "
# added to both prompts only when the transcript has marked lines
DONATION = """
Строки с пометкой «ДОНАТ (текст зрителя, зачитан синтезатором):» — не слова стримера: текст написал \
зритель, его зачитал синтезатор речи. Клип с донатом и реакцией стримера на него годится. Приписывать \
стримеру слова доната нельзя — ни в подписи, ни в причине."""

# added to every prompt only with --voices
VOICES = """
Пометки «ГОЛОС 1:», «ГОЛОС 2:» в начале строк — кто говорит: разные номера — разные люди. Номер не говорит, кто из \
них стример: это может быть и гость, и видео, которое он смотрит. Номера действуют только внутри этого отрывка. \
Пометки сделаны автоматически и бывают неверны; у строки без номера голос не определён."""
VOICE_SLOTS = 3  # with --voices the texts are longer: fewer calls at once, more tokens for each, the same video memory

CHAT_BIN = 15  # seconds of chat counted together
CHAT_AROUND = 600  # seconds each side: the usual rate is the median bin among these
CHAT_TIMES, CHAT_MIN = 2, 10  # a burst: at least so many times the usual rate, and at least so many messages
CHAT_LINE = re.compile(r"^\[(\d+):(\d\d):(\d\d)\] [^:]*:(.*)")  # [h:mm:ss] nickname: text
LAUGH = re.compile(r"хах|азаз|\bору\b|\bржу|\b(?:лол|кек|lol|kek|xd)|lul|\){3,}|[😂🤣]", re.I)
CHAT_LABEL = "ЧАТ: "
# added to both prompts only with --chat
CHAT = """
Строки, которые начинаются с «ЧАТ:», — не речь, и времени у них нет: это отметка, что зрители здесь писали в чат \
намного чаще обычного. «×3» — втрое чаще, чем обычно в эти минуты; «смех» — доля сообщений со смехом. Всплеск — \
подсказка, что зрители на что-то отреагировали. Чат отстаёт на несколько секунд, поэтому причину ищи в строках \
чуть выше отметки. Сам по себе всплеск момент годным не делает: чат оживляют и розыгрыши, и донаты. Суди по \
тому, что сказано."""

_STR = {"type": "string"}
SCHEMA1 = {"type": "object", "required": ["score", "reason"],
           "properties": {"score": {"type": "integer"}, "reason": _STR}}
SCHEMA2 = {"type": "object", "required": ["clips"], "properties": {"clips": {
    "type": "array", "maxItems": 2, "items": {
        "type": "object", "required": ["start", "end", "score", "caption", "reason"],
        "properties": {"start": {"type": "number"}, "end": {"type": "number"},
                       "score": {"type": "integer"}, "caption": _STR, "reason": _STR}}}}}


RECAP = """Ты озаглавливаешь короткий вертикальный клип из записи стрима.
Тебе дают карточку канала (кто стример, что на стримах, словарик, какой должна быть подпись) и \
расшифровку речи клипа. Расшифровка сделана автоматически и может содержать ошибки, особенно в именах.
Верни одну подпись: пара слов (примерно от 2 до 5), которые озаглавливают тему клипа.
""" + CAPTION_RULES + """
Ответь только JSON: {"caption": "..."}"""
RECAP_SCHEMA = {"type": "object", "required": ["caption"], "properties": {"caption": {"type": "string"}}}

# asked only about neighbours that are close and short enough together (the user's words of 24.12.2026: two clips
# about different topics stay two); written before the first answer and not tuned on the saved pairs
TOPIC = """Ты монтируешь короткие вертикальные клипы из записи стрима.
Тебе дают расшифровку двух соседних клипов и того, что прозвучало между ними. В начале каждой строки — \
[начало–конец] строки в секундах от начала записи. Расшифровка сделана автоматически и может содержать ошибки, \
особенно в именах. Карточка канала, если она есть, только помогает понять, о чём речь.
Реши, соединять ли их в один ролик.
Одна тема — второй клип продолжает первый: та же история, тот же разговор или спор, тот же случай, реакция на него \
или его итог.
Разные темы — во втором начинается другое: новая история, новый вопрос, другой случай. Того, что клипы идут подряд, \
что говорит тот же человек или идёт та же игра, для одной темы мало.
Сомневаешься — считай темы разными.
Ответь только JSON: {"reason": "одно короткое предложение", "same_topic": true или false}"""
SCHEMA3 = {"type": "object", "required": ["reason", "same_topic"],
           "properties": {"reason": _STR, "same_topic": {"type": "boolean"}}}


# ── scheme: pure functions, covered by selftest ──────────────────────────────

def relines(words: list[dict]) -> list[dict]:
    """Transcript lines rebuilt from words: the segments of batched recognition are about 30 s long,
    too coarse for clip borders. A line ends at the end of a sentence, at a pause over 1 s or after 15 s."""
    out = []
    for w in words:
        last = out[-1] if out else None
        if (last is None or last["text"][-1:] in ".?!…" or w["s"] - last["e"] > 1 or w["e"] - last["s"] > 15
                or last["speaker"] != w.get("speaker")):  # a donation and the streamer never share a line
            out.append({"s": w["s"], "e": w["e"], "text": w["w"].strip(), "speaker": w.get("speaker")})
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


def chat_bursts(src) -> list[dict]:
    """Bins of CHAT_BIN seconds where the chat is much faster than usual around them: start, times, share of laughter."""
    count, laugh = Counter(), Counter()
    for x in Path(src).read_text(encoding="utf-8").splitlines():
        if m := CHAT_LINE.match(x):
            k = (int(m[1]) * 3600 + int(m[2]) * 60 + int(m[3])) // CHAT_BIN
            count[k] += 1
            laugh[k] += bool(LAUGH.search(m[4]))
    if not count:
        sys.exit("no messages in the chat file")
    last, near, out = max(count), CHAT_AROUND // CHAT_BIN, []
    for k in sorted(count):
        usual = max(1, median(count[j] for j in range(max(0, k - near), min(last, k + near) + 1)))
        if count[k] >= max(CHAT_MIN, CHAT_TIMES * usual):
            out.append({"s": k * CHAT_BIN, "times": round(count[k] / usual, 1), "laugh": round(100 * laugh[k] / count[k])})
    return out


def said(g: dict) -> str:
    """The text of a line with the label of its speaker: a donation, a voice (a number, see "voiced") or none."""
    who = g.get("speaker")
    return (DONATION_LABEL if who == "donation" else f"ГОЛОС {who}: " if who else "") + g["text"].strip()


def voiced(words: list[dict], pieces: list[dict], spans: list[tuple[float, float]]) -> list[dict]:
    """The lines of the words that start in the spans, cut also where the voice changes; the voices are numbered in the
    order they come in. The piece must cover all spans: the voices of two pieces have nothing in common."""
    lo, hi = spans[0][0], spans[-1][1]
    fit = [p for p in pieces if (p["s"] <= lo or p is pieces[0]) and (p["e"] >= hi or p is pieces[-1])]
    p = min(fit, key=lambda p: abs(p["s"] + p["e"] - lo - hi))  # none: an error, not a text with half of the voices
    own = [{**w, "speaker": v} for w, v in zip(words[p["at"]:], p["final"])]
    out = [g for s, e in spans for g in relines([w for w in own if s <= w["s"] < e])]
    names = {None: None, "donation": "donation"}
    return [{**g, "speaker": names.setdefault(g["speaker"], len(names) - 1)} for g in out]


def lines(segments: list[dict], s: float, e: float, with_end: bool, bursts=()) -> str:
    rows = [{**g, "text": said(g)}
            for g in segments if s <= g["s"] < e]
    out = [(g["s"], f"[{g['s']:.0f}–{g['e']:.0f}] {g['text']}" if with_end else f"[{g['s']:.0f}] {g['text']}") for g in rows]
    out += [(b["s"], f"{CHAT_LABEL}всплеск ×{b['times']:g}, смех {b['laugh']} %") for b in bursts if s <= b["s"] < e]
    return "\n".join(text for _, text in sorted(out, key=lambda x: x[0]))


def read_words(src: Path, limit: int = 0, marked=None) -> list[dict]:
    """Words of a transcript. With the file of the donation probe: a word inside one of its "donation" lines
    gets "speaker": "donation" (by time: the probe cuts its lines from the same words)."""
    segs = [json.loads(x) for x in src.read_text(encoding="utf-8").splitlines() if x.strip()]
    words = [w for g in segs for w in g["words"] if not limit or w["e"] <= limit]
    rows = [json.loads(x) for x in Path(marked).read_text(encoding="utf-8").splitlines() if x.strip()] if marked else []
    spans = sorted((r["s"], r["e"]) for r in rows if r["speaker"] == "donation")
    # shortcut: by time, so a zero-length word of the streamer on the very border of a donation line gets the
    # mark too (0-13 words a recording); if that matters - take the words in the order of the probe's lines
    for w in words:
        k = bisect.bisect_right(spans, (w["s"] + 0.01, float("inf"))) - 1
        if k >= 0 and w["e"] <= spans[k][1] + 0.01:
            w["speaker"] = "donation"
    return words


def card_top(path) -> str:
    """The part of the channel card that goes to a model: above the "---" line. Its text stays out of the repository."""
    return Path(path).read_text(encoding="utf-8").split("\n---")[0].strip()


def prompts(min_len: float, donations: bool, chat: bool = False, voices: bool = False) -> tuple[str, str]:
    """System prompts of pass 1 and pass 2."""
    note = (DONATION if donations else "") + (CHAT if chat else "") + (VOICES if voices else "")
    return PASS1 + note, PASS2.format(min_len=f"{min_len:g}") + note


def pass2_user(card: str, text: str) -> str:
    return f"Карточка канала:\n{card}\n\nРасшифровка:\n{text}" if card else text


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
        out.append({"s": float(s), "e": float(e), "score": score, "reason": str(c.get("reason", "")).strip(),
                    "caption": str(c.get("caption", "")).strip(' ."«»“”„')})  # as "recaption" tidies its captions
    return out


def fit(clip: dict, words: list[dict], lo: float, hi: float, min_len: float = MIN_LEN) -> dict | None:
    """Borders to "words" - the lines shown to the model: start to the nearest line start, end to the nearest
    line end, inside the context [lo, hi] the model has seen. Lines, not single words: the labels are whole
    seconds, and the word nearest to a rounded label was often the second of the line or the one before its last.
    Longer than MAX_LEN is cut at a border; shorter than min_len is dropped (the model is told to widen a short
    moment itself: the code does not guess where an episode ends)."""
    inside = [w for w in words if lo <= w["s"] and w["e"] <= hi]
    if not inside:
        return None
    s = min(inside, key=lambda w: abs(w["s"] - clip["s"]))["s"]
    ends = [w["e"] for w in inside if w["e"] > s]
    if not ends:
        return None
    e = min(ends, key=lambda x: abs(x - clip["e"]))
    if e - s > MAX_LEN:
        e = max(x for x in ends if x - s <= MAX_LEN)
    if e - s < min_len:
        return None
    return {**clip, "s": round(s, 2), "e": round(e, 2)}


def _tie(x) -> int:
    """Order among equal scores: the models score in steps of 5, ties are many, and breaking them
    by time would fill the shortlist and the top from the start of the recording."""
    return zlib.crc32(str(x).encode())


def _rank(c: dict) -> tuple:
    """Sort key, best first; a joined clip stands where its best part stood."""
    return min((-p["score"], _tie(p["s"])) for p in c.get("parts", [c]))


def no_overlaps(clips: list[dict]) -> list[dict]:
    """Best first; a clip that intersects a better one is removed."""
    kept = []
    for c in sorted(clips, key=_rank):
        if all(c["e"] <= k["s"] or c["s"] >= k["e"] for k in kept):
            kept.append(c)
    return kept


def parse_topic(reply: str) -> bool | None:
    """True - one topic, False - different ones, None - not the expected JSON."""
    obj = parse_json(reply) or {}
    return obj["same_topic"] if isinstance(obj.get("same_topic"), bool) and isinstance(obj.get("reason"), str) else None


def recap_caption(reply: str) -> str:
    """The caption of a model reply, without quotes around it and a full stop; a reply that is not JSON gives none."""
    return str((parse_json(reply) or {}).get("caption", "")).strip(' ."«»“”„')


def recap_user(card: str, text: str) -> str:
    # the reminder goes last: without it the models copied the sample captions of the card word for word
    return ((f"Карточка канала:\n{card}\n\n" if card else "") + f"Расшифровка клипа:\n{text}\n\n"
            "Озаглавь этот клип парой слов по его расшифровке. Образцы подписей из карточки не переписывай. "
            "Без мата, от третьего лица. Нет удачного заголовка — пустая строка.")


def topic_text(segs: list[dict], a: dict, b: dict) -> str:
    """What the model reads about two neighbours."""
    names = ("ПЕРВЫЙ КЛИП", "МЕЖДУ КЛИПАМИ", "ВТОРОЙ КЛИП")
    return "\n".join(f"=== {name} ===\n{lines(segs, s, e, True) or '(речи нет)'}" for name, (s, e) in zip(names, spans(a, b)))


def spans(*clips: dict) -> list[tuple[float, float]]:
    """Clips and what lies between them; 0.01 s: the borders of clips are rounded."""
    t = [x - 0.01 for c in clips for x in (c["s"], c["e"])]
    return list(zip(t, t[1:]))


def close(a: dict, b: dict) -> bool:
    return b["s"] - a["e"] <= JOIN_GAP and b["e"] - a["s"] <= MAX_LEN


def join_neighbours(clips: list[dict], same_topic) -> list[dict]:
    """Clips without overlaps -> best first; those at most JOIN_GAP apart are one clip, up to MAX_LEN, in the order
    of time, if same_topic(what is joined so far, the next clip). Score, caption and reason are of the best part ("recaption_joined"
    then writes a caption of the whole), the clips as they were stay in "parts"."""
    out = []
    for c in sorted(clips, key=lambda c: c["s"]):
        p = out[-1] if out else None
        if p and close(p, c) and same_topic(p, c):
            out[-1] = {**min(p, c, key=_rank), "s": p["s"], "e": c["e"], "parts": [*p.get("parts", [p]), c]}
        else:
            out.append(c)
    return sorted(out, key=_rank)


def shortlist(scored: list[dict]) -> list[dict]:
    """Best windows for pass 2; a neighbour of a chosen window is skipped: pass 2 sees it as context."""
    chosen = []
    for w in sorted(scored, key=lambda w: (-w["score"], _tie(w["i"]))):
        if len(chosen) < SHORTLIST and all(abs(w["i"] - c["i"]) > 1 for c in chosen):
            chosen.append(w)
    return chosen


# ── model: llama.cpp server on localhost ─────────────────────────────────────

def chat(messages: list[dict], max_tokens: int, **more) -> dict:
    body = {"messages": messages, "temperature": 0, "seed": 1, "max_tokens": max_tokens,
            "chat_template_kwargs": {"enable_thinking": False}, **more}
    req = urllib.request.Request(f"http://127.0.0.1:{PORT}/v1/chat/completions",
                                 json.dumps(body).encode(), {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=600) as r:
        return json.load(r)


def ask(system: str, user: str, schema: dict, max_tokens: int) -> tuple[str, dict]:
    d = chat([{"role": "system", "content": system}, {"role": "user", "content": user}], max_tokens,
             response_format={"type": "json_schema", "json_schema": {"name": "reply", "schema": schema}})
    return d["choices"][0]["message"].get("content") or "", d.get("usage", {})


def low_priority() -> None:
    """Below normal for this process; children inherit it. The user works on the same PC (decision of 22.12.2026)."""
    k = ctypes.windll.kernel32
    k.GetCurrentProcess.restype = ctypes.c_void_p
    k.SetPriorityClass(ctypes.c_void_p(k.GetCurrentProcess()), 0x4000)


def server_size(slots: int | None = None) -> list[str]:
    """Tokens and slots of the server. PARALLEL is read at the call: other scripts set it to 1 before the start."""
    return ["-c", str(PARALLEL * SLOT_CTX), "-np", str(slots or PARALLEL)]


def start_server(model: str, ngl: int, slots: int | None = None) -> tuple[subprocess.Popen, float]:
    OUT.mkdir(parents=True, exist_ok=True)
    try:  # a server left by a killed run would answer for another model
        urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health", timeout=2)
        taken = True
    except urllib.error.HTTPError:  # a server that is still loading answers 503
        taken = True
    except OSError:
        taken = False
    if taken:
        sys.exit(f"port {PORT} is taken: stop the old llama-server first")
    t = time.time()
    log = open(OUT / "llama-server.log", "w", encoding="utf-8")
    p = subprocess.Popen([str(SERVER), "-m", str(DEV / "models" / "llm" / MODELS[model]),
                          "-ngl", str(ngl), *server_size(slots),
                          "--host", "127.0.0.1", "--port", str(PORT), "--no-webui", "--reasoning-budget", "0",
                          *(["--device", "none"] if ngl == 0 else [])],  # CPU run: leave the video card alone
                         stdout=log, stderr=subprocess.STDOUT,
                         creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS)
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


def read_journal(journal: Path) -> list[dict]:
    """Rows of a call journal; a line torn by a crash is dropped (the call is asked again) and closed
    with a line break, so the next row does not stick to it."""
    if not journal.exists():
        return []
    text, rows = journal.read_text(encoding="utf-8"), []
    for line in text.splitlines():
        try:
            rows.append(json.loads(line))
        except ValueError:
            pass
    if text and not text.endswith("\n"):
        with open(journal, "a", encoding="utf-8") as f:
            f.write("\n")
    return rows


def logger(journal: Path, rows: list[dict]):
    """log(row): the row goes to "rows" and to the journal at once."""
    def log(row: dict) -> None:
        rows.append({**row, "t": time.time()})
        with open(journal, "a", encoding="utf-8") as f:
            f.write(json.dumps(rows[-1], ensure_ascii=False) + "\n")
    return log


def once(k: str, i: list, rows: list[dict], log, call) -> str:
    """The reply to a question of kind k about i: from the journal, or call() -> (reply, usage), which goes there."""
    row = next((r for r in rows if r["k"] == k and r["i"] == i), None)
    if row is None:
        reply, use = call()
        row = {"k": k, "i": i, "reply": reply, "in": use.get("prompt_tokens", 0), "out": use.get("completion_tokens", 0)}
        log(row)
    return row["reply"]


def topic_judge(segs: list[dict], card: str, donations: bool, rows: list[dict], log, ask=ask, voices=None):
    """same_topic(a, b) for "join_neighbours": the answer of the model, from the journal if it is there.
    A reply that is not the expected JSON is a no: two clips are safer than a wrong whole.
    voices(spans) -> lines with voices instead of "segs"."""
    def same_topic(a: dict, b: dict) -> bool:
        return parse_topic(once("p3", [a["s"], a["e"], b["s"], b["e"]], rows, log, lambda: ask(
            TOPIC + (DONATION if donations else "") + (VOICES if voices else ""),
            pass2_user(card, topic_text(voices(spans(a, b)) if voices else segs, a, b)), SCHEMA3, 200))) is True
    return same_topic


def recaption_joined(clips: list[dict], segs: list[dict], card: str, donations: bool, rows: list[dict], log, ask=ask, voices=None) -> None:
    """A joined clip gets a caption of the whole; the captions of the parts stay in "parts". A question of its own,
    not a field of the topic one: that prompt stays as it was compared with the ratings."""
    for c in clips:
        if "parts" in c:
            text = "\n".join(said(g) for g in (voices(spans(c)) if voices else segs) if c["s"] - 0.01 <= g["s"] < c["e"] - 0.01)
            c["caption"] = recap_caption(once("cap", [c["s"], c["e"]], rows, log, lambda: ask(
                RECAP + (DONATION if donations else "") + (VOICES if voices else ""), recap_user(card, text), RECAP_SCHEMA, 80)))


def pass_seconds(rows: list[dict]) -> dict:
    """Seconds per pass over all attempts of a run: from each "start" row to the last call logged after it."""
    total, cur = {1: 0.0, 2: 0.0, 3: 0.0}, None
    for r in rows + [{"k": "start"}]:
        if r["k"] == "start":
            if cur:
                total[cur[0]] += cur[2] - cur[1]
            cur = (r["pass"], r["t"], r["t"]) if "pass" in r else None
        else:
            cur = (cur[0], cur[1], r["t"])
    return total


def context(w: dict) -> tuple[float, float]:
    """What pass 2 sees around a window."""
    return w["s"] - CONTEXT_PAD, w["e"] + CONTEXT_AFTER


def voice_view(rec: str, words: list[dict], segs: list[dict], folder: str):
    """-> voices(spans) for clips and shown(lo, hi) for windows: the same words as without voices, cut and labelled.
    The transfer to words is that of check 18."""
    from check18_voices import run as v  # here: that module imports this one
    rttms = {int(p.stem): v.read_rttm(p.read_text(encoding="utf-8")) for p in Path(folder).glob("*.rttm")}
    if not Path(folder).name.startswith(f"chunks_{rec}__"):
        sys.exit(f"{folder}: the voices of another recording")
    if not rttms or sorted(rttms) != list(range(0, max(rttms) + 1, STEP)) or max(rttms) + v.CHUNK < words[-1]["s"]:
        sys.exit(f"{folder}: pieces are missing, run the command voices again")
    pieces = v.pieces_of(words, rttms, v.CHUNK)
    for p in pieces:
        p["final"] = v.final(words[p["at"]:p["at"] + len(p["voices"])], p["voices"])

    def shown(lo: float, hi: float) -> list[dict]:
        plain = [g for g in segs if lo <= g["s"] < hi]
        # the lines without voices decide what is shown: a line belongs to an excerpt by its start
        return voiced(words, pieces, [(plain[0]["s"], plain[-1]["e"])]) if plain else []
    return lambda parts: voiced(words, pieces, parts), shown


def voices(a) -> None:
    """Pieces every STEP seconds and not every 3 minutes as in check 18: pass 2 reads 4.5 minutes at once, and only so
    a piece of 5 minutes covers every such excerpt whole."""
    from check18_voices import run as v
    v.OUT, v.CHUNK_STEP = OUT, STEP
    v.chunks(argparse.Namespace(rec=a.rec, offline=False, onset=0.4, device="vulkan:0"))


def find(a) -> None:
    src = transcript(a.rec, a.transcript)
    words = read_words(src, a.limit, a.donations)
    segs = relines(words)
    marked = sum(g["speaker"] == "donation" for g in segs)
    card = card_top(a.card) if a.card else ""
    bursts = chat_bursts(a.chat) if a.chat else []
    pass1, pass2 = prompts(a.min_len, bool(marked), bool(a.chat), bool(a.voices))
    wins = windows(segs)
    voices, shown = voice_view(a.rec, words, segs, a.voices) if a.voices else (None, lambda lo, hi: segs)
    if a.dry:
        chars = sum(len(lines(shown(w["s"], w["e"]), w["s"], w["e"], False, bursts)) for w in wins)
        chars2 = max(len(lines(shown(*x), *x, True, bursts)) for x in (context(w) for w in wins))
        print(json.dumps({"rec": a.rec, "transcript": src.name, "segments": len(segs), "words": len(words),
                          "audio_s": segs[-1]["e"], "windows": len(wins), "pass1_chars": chars, "pass2_max_chars": chars2,
                          "donation_lines": marked, "chat_bursts": len(bursts),
                          "windows_with_bursts": sum(any(w["s"] <= b["s"] < w["e"] for b in bursts) for w in wins)}, ensure_ascii=False))
        return
    tag = f"{a.run}__{a.model}" + (f"__first{a.limit}s" if a.limit else "")
    out = OUT / a.rec / f"{tag}.json"
    if out.exists():
        print(f"{a.rec} {tag}: done before, skipped", flush=True)
        return
    out.parent.mkdir(parents=True, exist_ok=True)
    # every answered call is journaled at once: a rerun after a crash asks only what is missing
    journal = out.with_suffix(".calls.jsonl")
    # shortcut: the journal is trusted to belong to this transcript and these prompts; change them -> new --run letter
    rows = read_journal(journal)
    attempts = 1 + sum(r["k"] == "start" and r["pass"] == 1 for r in rows)
    log = logger(journal, rows)

    def one(w):
        return w, *ask(pass1, lines(shown(w["s"], w["e"]), w["s"], w["e"], False, bursts), SCHEMA1, 200)

    def two(w):
        text = lines(shown(*context(w)), *context(w), True, bursts)
        return w, *ask(pass2, pass2_user(card, text), SCHEMA2, 900)

    gpu_base = gpu_mib()
    slots = VOICE_SLOTS if a.voices else PARALLEL
    server, load_s = start_server(a.model, a.ngl, slots)
    try:
        with ThreadPoolExecutor(slots) as pool:
            for k, fn, todo in (("p1", one, lambda: wins), ("p2", two, lambda: shortlist(wins))):
                done = {r["i"] for r in rows if r["k"] == k}
                log({"k": "start", "pass": int(k[1])})
                for w, reply, use in pool.map(fn, [w for w in todo() if w["i"] not in done]):
                    log({"k": k, "i": w["i"], "reply": reply, "in": use.get("prompt_tokens", 0),
                         "out": use.get("completion_tokens", 0)})
                if k == "p1":
                    for r in (r for r in rows if r["k"] == "p1"):
                        wins[r["i"]].update(parse_pass1(r["reply"]) or {"score": 0, "reason": "reply not parsed"})
        short = {w["i"] for w in shortlist(wins)}
        p1 = [r for r in rows if r["k"] == "p1"]
        p2 = [r for r in rows if r["k"] == "p2" and r["i"] in short]
        bad = {"p1": sum(parse_pass1(r["reply"]) is None for r in p1), "p2": 0, "p2_clips_dropped": 0}
        clips = []
        for r in p2:
            w, got = wins[r["i"]], parse_pass2(r["reply"])
            bad["p2"] += got is None
            for c in got or []:
                lo, hi = context(w)
                own = shown(lo, hi)
                hi = max((g["e"] for g in own if lo <= g["s"] < hi), default=hi)  # the last line shown may end later
                c = fit({**c, "window": w["i"]}, own, lo, hi, a.min_len)
                bad["p2_clips_dropped"] += c is None
                clips += [c] if c else []
        log({"k": "start", "pass": 3})
        clips = join_neighbours(no_overlaps(clips), topic_judge(segs, card, bool(marked), rows, log, voices=voices))
        recaption_joined(clips, segs, card, bool(marked), rows, log, voices=voices)
        gpu_peak = gpu_mib()
    finally:
        server.terminate()
    p3 = [r for r in rows if r["k"] == "p3"]
    bad["p3"] = sum(parse_topic(r["reply"]) is None for r in p3)
    bad["cap"] = sum(parse_json(r["reply"]) is None for r in rows if r["k"] == "cap")
    secs = pass_seconds(rows)
    audio_s = segs[-1]["e"] if segs else 0
    run = {"rec": a.rec, "run": a.run, "model": a.model, "file": MODELS[a.model], "transcript": src.name,
           "limit_s": a.limit, "ngl": a.ngl, "audio_s": audio_s, "windows": len(wins),
           "min_len": a.min_len, "card": bool(card), "donation_lines": marked,
           "voices": bool(a.voices), "chat": bool(a.chat), "chat_bursts": len(bursts), "context_after_s": CONTEXT_AFTER,
           "shortlist": len(p2), "clips": len(clips), "attempts": attempts, "load_s": round(load_s, 1),
           "p1_s": round(secs[1], 1), "p2_s": round(secs[2], 1), "p3_s": round(secs[3], 1),
           "pairs_asked": len(p3), "joined": sum("parts" in c for c in clips),
           "s_per_hour": round(sum(secs.values()) / audio_s * 3600, 1) if audio_s else None,
           "p1_in": sum(r["in"] for r in p1), "p1_out": sum(r["out"] for r in p1),
           "p2_in": sum(r["in"] for r in p2), "p2_out": sum(r["out"] for r in p2),
           "unparsed": bad, "gpu_base_mib": gpu_base, "gpu_peak_mib": gpu_peak, "priority": "below normal",
           "when": time.strftime("%Y-%m-%d %H:%M:%S")}
    out.write_text(json.dumps({"run": run, "windows": wins, "clips": clips}, ensure_ascii=False, indent=1),
                   encoding="utf-8")
    with open(OUT / "runs.jsonl", "a", encoding="utf-8") as f:
        f.write(json.dumps(run, ensure_ascii=False) + "\n")
    print(json.dumps(run, ensure_ascii=False), flush=True)


def saved(f: str, a) -> tuple[dict, list[dict], bool]:
    """A saved run, the lines of its transcript, whether they have marks of donations; stops if the arguments differ."""
    d = json.loads(Path(f).read_text(encoding="utf-8"))
    rec = d["run"]["rec"]
    if d["run"].get("voices"):
        sys.exit(f"{f}: made with voices, this command shows the model none")
    if d["run"]["card"] != bool(a.card) or d["run"]["transcript"] != transcript(rec, None).name:
        sys.exit(f"{f}: made with another transcript, or the card is given here and not there (or the reverse)")
    marked = DATA / "check15" / "marked" / f"{rec}.jsonl" if d["run"]["donation_lines"] else None
    return d, relines(read_words(transcript(rec, None), 0, marked)), bool(marked)


def captions(a) -> None:
    """New captions for the joined clips of saved runs -> a copy of each run in --out, where "sheet.py --dir" finds it.
    Moments stay; prints numbers alone."""
    card = card_top(a.card) if a.card else ""
    jobs = []
    for f in a.runs:
        out = OUT / json.loads(Path(f).read_text(encoding="utf-8"))["run"]["rec"] / Path(f).name
        if out.exists():  # done before, or a run of another folder: never written over
            print(f"{out}: is there already, skipped", flush=True)
        else:
            jobs.append((out, *saved(f, a)))
    if not jobs:
        return
    gpu_base = gpu_mib()
    server, load_s = start_server(a.model, 99)
    try:
        for out, d, segs, marked in jobs:
            out.parent.mkdir(parents=True, exist_ok=True)
            # shortcut: as in "find": another card, prompt or run with the same borders -> a new --out
            journal = OUT / f"{d['run']['rec']}__{a.model}.calls.jsonl"
            rows = read_journal(journal)
            recaption_joined(d["clips"], segs, card, marked, rows, logger(journal, rows))
            part = out.with_suffix(".part")  # a file cut halfway must not pass for a finished one
            part.write_text(json.dumps(d, ensure_ascii=False, indent=1), encoding="utf-8")
            part.replace(out)
            new = [c["caption"] for c in d["clips"] if "parts" in c]
            print(f"{d['run']['rec']} captions {len(new)} empty {new.count('')} "
                  f"not parsed {sum(parse_json(r['reply']) is None for r in rows)}", flush=True)
        print(f"load {load_s:.0f} s, video card {gpu_base} -> {gpu_mib()} MiB")
    finally:
        server.terminate()
        server.wait()


def topics(a) -> None:
    """Every pair of neighbours up to a.near apart of saved runs -> the answer of the model, one journal per recording.
    Pairs outside JOIN_GAP or MAX_LEN are asked for reference. Prints numbers alone: the reasons retell the stream."""
    jobs = []
    for f in a.runs:
        d, segs, marked = saved(f, a)
        if any("parts" in c for c in d["clips"]):
            sys.exit(f"{f}: the clips are joined already")
        rec, clips = d["run"]["rec"], sorted(d["clips"], key=lambda c: c["s"])
        jobs.append((rec, segs, marked, [p for p in zip(clips, clips[1:]) if p[1]["s"] - p[0]["e"] <= a.near]))
    gpu_base = gpu_mib()
    server, load_s = start_server(a.model, 99)
    try:
        for rec, segs, marked, pairs in jobs:
            # shortcut: as in "find": another card, prompt or run with the same borders -> a new --out
            journal = OUT / f"{rec}__{a.model}.calls.jsonl"
            rows = read_journal(journal)
            judge = topic_judge(segs, card_top(a.card) if a.card else "", marked, rows, logger(journal, rows))
            for x, y in pairs:
                print(f"{rec} gap {y['s'] - x['e']:.1f} whole {y['e'] - x['s']:.0f} close {close(x, y)} same_topic {judge(x, y)}", flush=True)
            print(f"{rec} not parsed {sum(parse_topic(r['reply']) is None for r in rows)} longest input {max((r['in'] for r in rows), default=0)}")
        print(f"load {load_s:.0f} s, video card {gpu_base} -> {gpu_mib()} MiB")
    finally:
        server.terminate()
        server.wait()


def batch(a) -> None:
    for rec in a.recs:
        for model in MODELS:
            find(argparse.Namespace(rec=rec, model=model, run=a.run, transcript=None, limit=0, ngl=99, dry=False,
                                    min_len=a.min_len, card=a.card, donations=None, chat=None, voices=None))


# ── selftest ─────────────────────────────────────────────────────────────────

# Reply shapes: the first of each kind is what the trial run returned (text replaced, no names);
# the rest are the ways a reply can break.
THIRD = next(x for x in CAPTION_RULES.split("\n") if x.startswith("- От третьего лица"))
OLD_PROMPTS = [234670700, 3733280436]
RECORDED1 = [
    ('{"score": 35, "reason": "Обычный комментарий к игре без яркой развязки."}', 35),
    ('<think>\nОтрывок про настройки.\n</think>\n\n```json\n{"score": 12, "reason": "Техническая пауза."}\n```', 12),
    ('Вот оценка: {"score": 140, "reason": "Смешно"} Надеюсь, помог!', 100),
    ('{"score": "высокая"}', None),
    ('{"score": 70, "reason": "оборвано', None),
]
RECORDED2 = ('{"clips": [{"start": 100, "end": 131, "score": 80, "hook": "строка прежних ответов", '
             '"caption": " «Спор за десять секунд». ", "reason": "Неожиданная развязка."}, '
             '{"start": "?", "end": 150, "score": 50, "caption": "", "reason": ""}]}')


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
    assert len(clips) == 1 and clips[0]["s"] == 100 and clips[0]["caption"] == "Спор за десять секунд", clips
    # the hook line is gone (decision of 23.12.2026): not asked, not required, not kept from an old reply
    assert "hook" not in clips[0] and "hook" not in PASS2 and "hook" not in json.dumps(SCHEMA2)
    assert parse_pass2("нет клипов") is None and parse_pass2('{"clips": []}') == []
    c = fit({"s": 101.0, "e": 131.0, "score": 80}, words, 60, 240)
    assert (c["s"], c["e"]) == (100.0, 130.8), c  # nearest word start and nearest word end
    # a line [10.6-34.4] is shown as [11–34]: the borders go to the line, not to the words nearest to 11 and 34
    told = [{"s": 10.6, "e": 34.4}, {"s": 35.0, "e": 36.0}]
    inner = [{"s": 10.6, "e": 10.9}, {"s": 11.1, "e": 33.9}, {"s": 34.0, "e": 34.4}, {"s": 35.0, "e": 36.0}]
    assert [(c["s"], c["e"]) for c in (fit({"s": 11, "e": 34}, x, 0, 60) for x in (told, inner))] == [(10.6, 34.4), (11.1, 33.9)]
    assert fit({"s": 100.0, "e": 116.0, "score": 80}, words, 60, 240) is None  # shorter than 20 s
    assert fit({"s": 100.0, "e": 116.0, "score": 80}, words, 60, 240, 10)["e"] == 116.8  # the lower limit is a parameter
    assert fit({"s": 100.0, "e": 104.0, "score": 80}, words, 60, 240, 10) is None
    p1, p2 = prompts(20, False)
    assert "от 20 секунд" in p2 and "{" not in p2.split("Ответь только JSON")[0] and '{"clips": [{"start"' in p2
    assert DONATION not in p1 + p2 and p1 == PASS1  # no marks in the transcript: no word about them
    assert all(DONATION in p for p in prompts(10, True))
    # a marked transcript: the mark of a segment or a word reaches the line, and the line never mixes speakers
    with tempfile.TemporaryDirectory() as tmp:
        src = Path(tmp) / "t.jsonl"
        src.write_text(json.dumps({"words": [
            {"s": 0.0, "e": 0.4, "w": "привет"}, {"s": 0.5, "e": 0.9, "w": "стример"}, {"s": 1.0, "e": 1.4, "w": "как"},
            {"s": 1.5, "e": 1.9, "w": "дела."}, {"s": 2.0, "e": 2.4, "w": "Нормально."}]}), encoding="utf-8")
        probe = Path(tmp) / "marked.jsonl"  # the format of check 15: lines, no words
        probe.write_text("\n".join(json.dumps(r) for r in (
            {"s": 0.0, "e": 0.4, "text": "привет", "speaker": "streamer"},
            {"s": 0.5, "e": 1.9, "text": "стример как дела.", "speaker": "donation"},
            {"s": 2.0, "e": 2.4, "text": "Нормально.", "speaker": "streamer"})), encoding="utf-8")
        assert all(g["speaker"] is None for g in relines(read_words(src)))  # no file: as before
        marked = relines(read_words(src, 0, probe))
        assert [(g["text"], g["speaker"]) for g in marked] == [
            ("привет", None), ("стример как дела.", "donation"), ("Нормально.", None)], marked
        assert lines(marked, 0, 9, True) == f"[0–0] привет\n[0–2] {DONATION_LABEL}стример как дела.\n[2–2] Нормально."
        assert DONATION_LABEL.strip() in DONATION and len(read_words(src, 1, probe)) == 2
        (Path(tmp) / "card.md").write_text("Кто стример\nсловарик\n---\nзаметки не для модели", encoding="utf-8")
        card = card_top(Path(tmp) / "card.md")
        assert card == "Кто стример\nсловарик" and pass2_user("", "t") == "t"
        assert pass2_user(card, "[0–1] т") == "Карточка канала:\nКто стример\nсловарик\n\nРасшифровка:\n[0–1] т"
    # the chat: a steady rate of 5 messages in a bin, one bin of 12 with laughter, one of 9 (fast, but too few)
    with tempfile.TemporaryDirectory() as tmp:
        chat = Path(tmp) / "chat.txt"
        chat.write_text("\n".join(f"[0:{t // 60:02d}:{t % 60:02d}] ник{'лол' * (k < 3)}: {'АХАХА' if t == 45 and k < 3 else 'секрет'}"
                                  for t in range(0, 1200, 15) for k in range({45: 12, 90: 9}.get(t, 5))), encoding="utf-8")
        bursts = chat_bursts(chat)
        assert bursts == [{"s": 45, "times": 2.4, "laugh": 25}], bursts  # a nickname is not laughter
    mark = "ЧАТ: всплеск ×2.4, смех 25 %"
    assert lines(segs, 40, 60, False, bursts) == f"[40] строка 40\n{mark}\n[50] строка 50"
    assert lines(segs, 40, 50, True, bursts) == f"[40–49] строка 40\n{mark}" and mark not in lines(segs, 50, 90, True, bursts)
    # without --chat the prompts are those of run A2d, but for the line about the third person (24.12.2026)
    assert [zlib.crc32("".join(prompts(20, d)).replace(THIRD, "- Не от первого лица.").encode()) for d in (False, True)] == OLD_PROMPTS
    assert all(THIRD in p and "первого лица" not in p for p in (prompts(20, True)[1], RECAP)) and "от третьего лица" in recap_user("", "")
    assert all(p == q + CHAT for p, q in zip(prompts(20, True, True), prompts(20, True))) and CHAT_LABEL.strip() in CHAT
    # the voices: numbered anew in every excerpt, a donation is not a voice, the words are the same as without them
    assert all(q == p + VOICES for p, q in zip(prompts(20, True, True), prompts(20, True, True, True)))
    ws = [{"s": float(t), "e": t + 0.9, "w": f"с{t}"} for t in range(0, 40)]
    ws[12]["speaker"] = "donation"
    who = ["a"] * 10 + ["b"] * 2 + ["donation"] + ["b"] * 7 + ["a"] * 10 + [None] * 10
    pieces = [{"s": 0, "e": 25, "at": 0, "final": who[:25]}, {"s": 10, "e": 40, "at": 10, "final": who[10:]}]
    assert [(g["s"], g["speaker"]) for g in voiced(ws, pieces, [(8, 24)])] == [(8, 1), (10, 2), (12, "donation"), (13, 2), (20, 1)]
    got = voiced(ws, pieces, [(13, 29), (29, 33)])  # only the second piece covers it; a border of a clip cuts a line
    assert [(g["s"], g["speaker"]) for g in got] == [(13, 1), (20, 2), (29, 2), (30, None)], got
    assert lines(got, 29, 33, True) == "[29–30] ГОЛОС 2: с29\n[30–33] с30 с31 с32"
    try:
        voiced(ws, pieces + [{"s": 30, "e": 60, "at": 30, "final": who[30:]}], [(5, 33)])
        raise AssertionError("no piece covers this excerpt")
    except ValueError:
        pass
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp) / "chunks_К1-З5__onset0.4"
        folder.mkdir()
        long_ws = [{"s": float(t), "e": t + 0.9, "w": "с"} for t in range(0, 420, 5)]
        for t in (0, 120):
            (folder / f"{t:06}.rttm").write_text("SPEAKER rec 1 0.0 300.0 <NA> <NA> speaker_0 <NA> <NA>\n", encoding="utf-8")
        for rec, start in (("К1-З3", 60), ("К1-З5", None), ("К1-З5", 60)):  # another recording, a piece lost, all there
            if start:
                (folder / f"{start:06}.rttm").write_text("SPEAKER rec 1 0.0 300.0 <NA> <NA> speaker_0 <NA> <NA>\n", encoding="utf-8")
            else:
                (folder / "000060.rttm").unlink()
            try:
                view = voice_view(rec, long_ws, relines(long_ws), str(folder))
            except SystemExit:
                view = None
            assert bool(view) == (rec == "К1-З5" and start == 60), (rec, start)
        assert {g["speaker"] for g in view[1](60, 330)} == {1}
    seen = []
    topic_judge([], "", True, [], lambda r: None, lambda system, user, *_: (seen.append(system + user), ("", {}))[1],
                voices=lambda x: voiced(ws, pieces, x))({"s": 13.0, "e": 19.9}, {"s": 20.0, "e": 29.9})
    assert VOICES in seen[0] and "ГОЛОС 1: с13" in seen[0] and "[20–30] ГОЛОС 2: с20" in seen[0] and "(речи нет)" in seen[0], seen
    joined_clip = [{"s": 10.0, "e": 20.9, "caption": "", "parts": []}]
    recaption_joined(joined_clip, [], "", True, [], lambda r: None, lambda system, user, *_: (seen.append(system + user), ("", {}))[1],
                     voices=lambda x: voiced(ws, pieces, x))
    assert VOICES in seen[1] and f"ГОЛОС 1: с10 с11\n{DONATION_LABEL}с12\nГОЛОС 1: с13" in seen[1] and "ГОЛОС 2: с20" in seen[1], seen[1]
    long = fit({"s": 0.0, "e": 900.0, "score": 80}, words, 0, 500)
    assert long["e"] - long["s"] <= MAX_LEN and long["e"] == 176.8, long
    assert fit({"s": 300.0, "e": 330.0, "score": 80}, words, 290, 340) is None  # no words in the context
    kept = no_overlaps([{"s": 0, "e": 30, "score": 50}, {"s": 20, "e": 60, "score": 90}, {"s": 60, "e": 80, "score": 10}])
    assert [k["score"] for k in kept] == [90, 10], kept

    def joined(*clips, same=lambda a, b: True):  # (start, end, score) -> the same after joining, best first
        return [(c["s"], c["e"], c["score"], c["caption"], len(c.get("parts", [])))
                for c in join_neighbours([{"s": s, "e": e, "score": x, "caption": str(x)} for s, e, x in clips], same)]
    assert joined((75, 100, 90), (0, 60, 80)) == [(0, 100, 90, "90", 2)]  # 15 s apart: one clip, the better caption
    assert len(joined((0, 60, 80), (75.1, 100, 90))) == 2
    assert joined((0, 80, 90), (90, 180, 80)) == [(0, 180, 90, "90", 2)] and len(joined((0, 80, 90), (90, 180.1, 80))) == 2
    assert joined((0, 40, 70), (50, 90, 90), (100, 140, 80)) == [(0, 140, 90, "90", 3)]
    assert joined((0, 80, 70), (90, 150, 80), (160, 200, 90)) == [(160, 200, 90, "90", 0), (0, 150, 80, "80", 2)]  # too long for three
    # the topic: asked only about close pairs, the next one against the whole; a broken reply does not join
    replies, asked, rows = ['{"reason": "та же история", "same_topic": true}', '{"reason": "другое", "same_topic": false}'], [], []
    tmp = tempfile.TemporaryDirectory()
    journal = Path(tmp.name) / "j.jsonl"
    judge = topic_judge(segs, "", True, rows, logger(journal, rows), lambda system, user, *_: (asked.append(system + user), (replies[len(asked) - 1], {}))[1])
    chain = ((40, 60, 90), (70, 80, 80), (90, 100, 95), (300, 330, 70))
    assert joined(*chain, same=judge) == [(90, 100, 95, "95", 0), (40, 80, 90, "90", 2), (300, 330, 70, "70", 0)]
    assert len(asked) == 2 and DONATION in asked[0], asked
    assert asked[1].endswith("=== ПЕРВЫЙ КЛИП ===\n[40–49] строка 40\n[50–59] строка 50\n[60–69] строка 60\n[70–79] строка 70\n"
                             "=== МЕЖДУ КЛИПАМИ ===\n[80–89] строка 80\n=== ВТОРОЙ КЛИП ===\n[90–99] строка 90"), asked[1]
    again = topic_judge(segs, "", True, read_journal(journal), None, None)  # a rerun: the journal alone, nothing is asked
    assert joined(*chain, same=again) == joined(*chain, same=judge) and len(asked) == 2
    # the caption of the whole: asked about joined clips alone, over the text of all parts and of what lies between
    clips = join_neighbours([{"s": s, "e": e, "score": x, "caption": str(x)} for s, e, x in chain], again)
    recaption_joined(clips, segs, "", True, read_journal(journal), logger(journal, rows), lambda system, user, *_: (
        asked.append(system + user), ('{"caption": "Целое"}', {}))[1])
    assert [c["caption"] for c in clips] == ["95", "Целое", "70"] and [p["caption"] for p in clips[1]["parts"]] == ["90", "80"]
    assert len(asked) == 3 and "Расшифровка клипа:\nстрока 40\nстрока 50\nстрока 60\nстрока 70\n\n" in asked[2] and DONATION in asked[2]
    clips[1]["caption"] = ""
    recaption_joined(clips, segs, "", True, read_journal(journal), None, None)  # a rerun: the journal alone
    assert clips[1]["caption"] == "Целое"
    spoken = [{**g, "speaker": "donation"} if g["s"] == 50 else g for g in segs]
    recaption_joined(clips, spoken, "", True, [], lambda r: None, lambda system, user, *_: (asked.append(user), ("", {}))[1])
    assert f"строка 40\n{DONATION_LABEL}строка 50\nстрока 60" in asked[-1] and clips[1]["caption"] == ""
    global OUT
    keep, OUT = OUT, Path(tmp.name)
    done = OUT / "К1-З2" / "run.json"
    done.parent.mkdir()
    done.write_text('{"run": {"rec": "К1-З2"}}', encoding="utf-8")
    captions(argparse.Namespace(runs=[str(done)], card=None, model="qwen3.5-9b"))  # a run already there: no server, not touched
    assert done.read_text(encoding="utf-8") == '{"run": {"rec": "К1-З2"}}'
    OUT = keep
    tmp.cleanup()
    for reply in ("не JSON", '{"reason": "", "same_topic": "true"}', '{"same_topic": true}', "[]", ""):
        assert parse_topic(reply) is None and not topic_judge(segs, "", False, [], lambda r: None, lambda *_: (reply, {}))({"s": 0, "e": 10}, {"s": 20, "e": 30})
    rows = [{"k": "start", "pass": 1, "t": 0}, {"k": "p1", "t": 5}, {"k": "start", "pass": 1, "t": 100},
            {"k": "p1", "t": 107}, {"k": "start", "pass": 2, "t": 107}, {"k": "p2", "t": 110}]
    assert pass_seconds(rows) == {1: 12.0, 2: 3.0, 3: 0.0}, pass_seconds(rows)  # a crashed attempt counts up to its last call
    with tempfile.TemporaryDirectory() as tmp:
        j = Path(tmp) / "j.jsonl"
        j.write_text('{"k": "p1", "i": 0}\n{"k": "p1", "i": 1, "rep', encoding="utf-8")
        assert [r["i"] for r in read_journal(j)] == [0] and j.read_text(encoding="utf-8").endswith("\n")
        with open(j, "a", encoding="utf-8") as f:
            f.write('{"k": "p1", "i": 2}\n')
        assert [r["i"] for r in read_journal(j)] == [0, 2]  # the torn call is asked again, the next row survives
    scored = [{"i": i, "score": s} for i, s in enumerate([90, 95, 10, 80, 85])]
    assert [w["i"] for w in shortlist(scored)] == [1, 4], shortlist(scored)  # 0 and 3 are neighbours
    ties = [w["i"] for w in shortlist([{"i": i, "score": 85} for i in range(400)])]
    assert len(ties) == SHORTLIST and max(ties) > 300 and ties != sorted(ties), ties  # ties are not taken by time
    assert fit({"s": 458.0, "e": 470.0, "score": 80}, [{"s": 458.0, "e": 458.0, "w": "а"}], 400, 500) is None
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("selftest").set_defaults(fn=selftest)
    f = sub.add_parser("find")
    f.add_argument("rec")
    f.add_argument("--model", required=True, choices=MODELS)
    f.add_argument("--run", default="A", help="run name: A - text alone, as rated first; changed prompts - a new name")
    f.add_argument("--donations", help="the file of the donation probe: check15/marked/<recording>.jsonl")
    f.add_argument("--chat", help="the chat file of check 3: bursts of messages are marked in the text (run B)")
    f.add_argument("--voices", help="the folder of the command voices for this recording: lines get the number of the voice")
    f.add_argument("--transcript", help="transcript file, if the recording has several")
    f.add_argument("--limit", type=int, default=0, help="first N seconds only")
    f.add_argument("--ngl", type=int, default=99, help="layers on the video card; 0 = CPU")
    f.add_argument("--dry", action="store_true", help="read the transcript and cut the windows, no model")
    f.add_argument("--min-len", type=float, default=MIN_LEN, help="lower limit of a clip, seconds")
    f.add_argument("--card", help=f"the channel card for pass 2 (its text stays out of the repository), e.g. {CARD}")
    f.add_argument("--out", help="folder for results, the journal and the server log instead of check07")
    f.set_defaults(fn=find)
    b = sub.add_parser("batch")
    b.add_argument("recs", nargs="+")
    b.add_argument("--run", required=True, help="run name; A was made with the prompts of 22.12.2026, do not continue it")
    b.add_argument("--min-len", type=float, default=MIN_LEN)
    b.add_argument("--card")
    b.set_defaults(fn=batch)
    c = sub.add_parser("captions")
    c.add_argument("runs", nargs="+")
    c.add_argument("--model", required=True, choices=MODELS)
    c.add_argument("--card")
    c.add_argument("--out", required=True, help="folder for the new runs, the replies and the server log")
    c.set_defaults(fn=captions)
    v = sub.add_parser("voices")
    v.add_argument("rec")
    v.add_argument("--out", required=True)
    v.set_defaults(fn=voices)
    t = sub.add_parser("topics")
    t.add_argument("runs", nargs="+")
    t.add_argument("--model", required=True, choices=MODELS)
    t.add_argument("--card")
    t.add_argument("--near", type=float, default=JOIN_GAP, help="the longest gap to ask about, seconds; over the limit - for reference")
    t.add_argument("--out", required=True, help="folder for the answers and the server log")
    t.set_defaults(fn=topics)
    args = ap.parse_args()
    if getattr(args, "out", None):
        OUT = Path(args.out)
    low_priority()
    args.fn(args)
