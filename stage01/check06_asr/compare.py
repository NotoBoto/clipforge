"""Check 6: how much the models disagree with each other, and how far apart their word timestamps are.

    python stage01/check06_asr/compare.py            # prints tables, writes check06/compare.json

Disagreement is counted against the reference variant in 5-minute windows: words that differ, are missing or
extra, divided by the number of reference words. It is not an error rate: there is no human transcript.
"""
import json
import re
import statistics
import sys
from difflib import SequenceMatcher
from pathlib import Path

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
    print("| Запись | Вариант | Слов | Расхождение с эталоном, % | Сдвиг меток: медиана, с | 90 %, с | ≤ 0,2 с, % |")
    print("|---|---|---|---|---|---|---|")
    for rec, variants in found.items():
        ref = load_words(rec, REF)
        for v in variants:
            if v == REF:
                continue
            r = result[f"{rec}__{v}"] = compare(ref, load_words(rec, v))
            print(f"| {rec} | {v} | {r['words']} | {r['disagree_pct']} | {r['shift_median_s']} | "
                  f"{r['shift_p90_s']} | {r['shift_le_02_pct']} |")
        print(f"| {rec} | {REF} (эталон) | {len(ref)} | — | — | — | — |")
    (OUT / "compare.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
