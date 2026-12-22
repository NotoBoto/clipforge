"""Check 6: how much the models disagree with each other, and how far apart their word timestamps are.

    python stage01/check06_asr/compare.py            # prints tables, writes check06/compare.json

Disagreement is counted against the reference variant in 5-minute windows: words that differ, are missing or
extra, divided by the number of reference words. It is not an error rate: there is no human transcript.
"""
import json
import re
import statistics
import sys
import wave
from difflib import SequenceMatcher
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402

OUT = DATA / "check06"
REF = "large-v3__seq"
WINDOW = 300.0


def norm(word: str) -> str:
    return re.sub(r"[^\w]+", "", word.lower().replace("ё", "е"))


def load_words(rec: str, variant: str) -> list[tuple[float, float, str]]:
    """(start, end, normalised word) of a transcript; words that are only punctuation are dropped."""
    words = []
    with (OUT / "transcripts" / f"{rec}__{variant}.jsonl").open(encoding="utf-8") as f:
        for line in f:
            for w in json.loads(line)["words"]:
                if n := norm(w["w"]):
                    words.append((w["s"], w["e"], n))
    return words


def loudness_db(rec: str) -> np.ndarray:
    """RMS level of every second of the recording, dB relative to full scale."""
    with wave.open(str(OUT / "audio" / f"{rec}.wav")) as w:
        rate = w.getframerate()
        x = np.frombuffer(w.readframes(w.getnframes()), np.int16)
    x = x[: len(x) // rate * rate].reshape(-1, rate).astype(np.float32) / 32768.0
    return 20 * np.log10(np.sqrt((x ** 2).mean(axis=1)) + 1e-6)


STOCK = re.compile(r"продолжение следует|редактор субтитров|субтитры (сделал|делал|создавал|подогнал)", re.I)


def repeat_words(words: list[str]) -> int:
    """Words inside runs where a phrase of 1-5 words is said 4 or more times in a row (the first one counts too).
    Works across segment borders: the batched mode keeps its loops inside one long segment."""
    marked = [False] * len(words)
    for p in range(1, 6):
        run = 0  # how many words in a row equal the word p positions back
        for i in range(p, len(words) + 1):
            if i < len(words) and words[i] == words[i - p]:
                run += 1
                continue
            if run >= 3 * p:
                marked[i - run - p:i] = [True] * (run + p)
            run = 0
    return sum(marked)


def invented(rec: str, variant: str, db: np.ndarray) -> dict:
    """Signs of invented text: words that start in a silent second (below -60 dB: nobody can be speaking),
    words in looped phrases, and segments with the stock phrases Whisper is known to make up."""
    silent = stock = 0
    with (OUT / "transcripts" / f"{rec}__{variant}.jsonl").open(encoding="utf-8") as f:
        for line in f:
            seg = json.loads(line)
            silent += sum(int(w["s"]) < len(db) and db[int(w["s"])] < -60 for w in seg["words"])
            stock += bool(STOCK.search(seg["text"]))
    return {"silent_words": int(silent), "loop_words": repeat_words([w[2] for w in load_words(rec, variant)]),
            "stock_segments": stock}


def wall_seconds() -> list[dict]:
    """Whole-process time of a run: from the end of the previous run of the same batch to its own end.
    Includes interpreter start, reading the wav, loading the model, silence detection and features, which the
    run_s of the 22.12.2026 runs left out. Unknown for a run that did not directly follow another one."""
    from datetime import datetime
    out, prev = [], None
    for line in (OUT / "runs.jsonl").read_text(encoding="utf-8").splitlines():
        r = json.loads(line)
        end = datetime.strptime(r["when"], "%Y-%m-%d %H:%M:%S")
        wall = (end - prev).total_seconds() if prev else None
        prev = None if r["limit_s"] else end  # a trial run was started by hand, not by the batch
        if not r["limit_s"]:
            ok = wall is not None and wall < r["run_s"] + 900  # a longer gap means a break between batches
            out.append({"rec": r["rec"], "variant": f"{r['model']}__{r['mode']}", "run_s": r["run_s"],
                        "wall_s": wall if ok else None, "audio_h": r["audio_s"] / 3600})
    return out


def diff(ref: list, other: list) -> tuple[int, list[float]]:
    """Number of differing words (difflib alignment: an upper estimate of the edit distance) and
    the start-time differences of the words both variants agree on."""
    errors, shifts = 0, []
    sm = SequenceMatcher(None, [w[2] for w in ref], [w[2] for w in other], autojunk=False)
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            shifts += [abs(ref[i1 + k][0] - other[j1 + k][0]) for k in range(i2 - i1)]
        else:
            errors += max(i2 - i1, j2 - j1)
    return errors, shifts


def windows(words: list, size: float = WINDOW) -> dict[int, list]:
    out: dict[int, list] = {}
    for w in words:
        out.setdefault(int(w[0] // size), []).append(w)
    return out


def compare(ref: list, other: list) -> dict:
    # shortcut: a word on a window border can land in different windows of the two variants and count as
    # two differences (a few words per 5 minutes); align the whole recording if the numbers ever decide something
    rw, ow = windows(ref), windows(other)
    errors, shifts = 0, []
    for k in sorted(set(rw) | set(ow)):
        e, s = diff(rw.get(k, []), ow.get(k, []))
        errors += e
        shifts += s
    shifts.sort()
    return {"ref_words": len(ref), "words": len(other),
            "disagree_pct": round(100 * errors / max(len(ref), 1), 1),
            "shift_median_s": round(statistics.median(shifts), 2) if shifts else None,
            "shift_p90_s": round(shifts[int(len(shifts) * 0.9)], 2) if shifts else None,
            "shift_le_02_pct": round(100 * sum(s <= 0.2 for s in shifts) / len(shifts), 1) if shifts else None}


def main() -> None:
    found: dict[str, list[str]] = {}
    for p in sorted((OUT / "transcripts").glob("*.jsonl")):
        rec, variant = p.stem.split("__", 1)
        if "__first" not in variant:
            found.setdefault(rec, []).append(variant)
    result = {}
    print("| Запись | Вариант | Слов | Расхождение с эталоном, % | Сдвиг меток: медиана, с | 90 %, с | ≤ 0,2 с, % "
          "| Слов на тишине | Слов в повторах | Сегментов с шаблонной фразой |")
    print("|---|---|---|---|---|---|---|---|---|---|")
    for rec, variants in found.items():
        ref, db = load_words(rec, REF), loudness_db(rec)
        print(f"<!-- {rec}: silent seconds {int((db < -60).sum())} of {len(db)} -->")
        for v in variants:
            r = result[f"{rec}__{v}"] = invented(rec, v, db)
            if v == REF:
                print(f"| {rec} | {v} (эталон) | {len(ref)} | — | — | — | — | {r['silent_words']} | {r['loop_words']} | {r['stock_segments']} |")
                continue
            r.update(compare(ref, load_words(rec, v)))
            print(f"| {rec} | {v} | {r['words']} | {r['disagree_pct']} | {r['shift_median_s']} | "
                  f"{r['shift_p90_s']} | {r['shift_le_02_pct']} | {r['silent_words']} | {r['loop_words']} | {r['stock_segments']} |")
    print("\n| Запись | Вариант | Декодирование, с | Весь процесс, с | Весь процесс, с на час записи |")
    print("|---|---|---|---|---|")
    for w in wall_seconds():
        per_h = round(w["wall_s"] / w["audio_h"], 1) if w["wall_s"] else "—"
        print(f"| {w['rec']} | {w['variant']} | {w['run_s']} | {w['wall_s'] or '—'} | {per_h} |")
    (OUT / "compare.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
