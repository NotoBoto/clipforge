"""Check 6: fragments for the user to listen to, the rating sheet, and clips with word-by-word subtitles.

    python stage01/check06_asr/samples.py

Writes to the data folder, check06/samples/: frag_NN.mp4 (30 s, no subtitles), sheet.csv (texts of the models
per fragment, empty columns for the user's marks), subs_NN_<model>.mp4 (word-by-word subtitles burnt in).
Fragments are picked by loudness and word count, not by a human: the kind in the sheet is a guess.
"""
import csv
import json
import shutil
import statistics
import subprocess
import sys
import wave
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common.paths import DATA  # noqa: E402
from compare import OUT, REF, diff, load_words, windows  # noqa: E402

FRAG = 30.0
SHEET_VARIANTS = ["large-v3__seq", "large-v3-turbo__seq", "medium__seq"]
SUBS_VARIANTS = ["large-v3__seq", "large-v3-turbo__seq"]
SUBS_LEN = 45.0
KINDS = [("разговор", 4), ("игра с громким звуком", 3), ("крик", 3)]


def loudness_db(rec: str) -> np.ndarray:
    """RMS level of every second of the recording, dB relative to full scale."""
    with wave.open(str(OUT / "audio" / f"{rec}.wav")) as w:
        rate = w.getframerate()
        x = np.frombuffer(w.readframes(w.getnframes()), np.int16)
    x = x[: len(x) // rate * rate].reshape(-1, rate).astype(np.float32) / 32768.0
    return 20 * np.log10(np.sqrt((x ** 2).mean(axis=1)) + 1e-6)


def candidates(rec: str) -> list[dict]:
    db = loudness_db(rec)
    ref = windows(load_words(rec, REF), FRAG)
    other = windows(load_words(rec, SHEET_VARIANTS[1]), FRAG)
    out = []
    for k in range(len(db) // int(FRAG)):
        sec = db[k * int(FRAG):(k + 1) * int(FRAG)]
        words = ref.get(k, [])
        out.append({"rec": rec, "start": k * FRAG, "words": len(words), "loud": float(sec.mean()),
                    "burst": float(sec.max() - np.median(sec)), "peak": float(sec.max()),
                    "differs": diff(words, other.get(k, []))[0]})
    return out


def pick(cands: list[dict]) -> list[dict]:
    """About ten fragments of three kinds, spread over the recordings, no fragment twice."""
    spoken = [c for c in cands if c["words"] >= 15]
    loud_med = statistics.median(c["loud"] for c in spoken)
    loud_top = np.quantile([c["loud"] for c in spoken], 0.9)
    peak_top = np.quantile([c["peak"] for c in spoken], 0.9)
    pools = {
        "разговор": sorted((c for c in spoken if c["loud"] < loud_med), key=lambda c: -c["words"]),
        "игра с громким звуком": sorted((c for c in spoken if c["loud"] >= loud_top), key=lambda c: -c["loud"]),
        "крик": sorted((c for c in spoken if c["peak"] >= peak_top), key=lambda c: -c["burst"]),
    }
    recs = sorted({c["rec"] for c in cands})
    taken, out = set(), []
    for kind, n in KINDS:
        for i in range(n):
            want = recs[i % len(recs)]  # round-robin over the recordings
            pool = [c for c in pools[kind] if (c["rec"], c["start"]) not in taken]
            c = next((c for c in pool if c["rec"] == want), pool[0] if pool else None)
            if c:
                taken.add((c["rec"], c["start"]))
                out.append({**c, "kind": kind})
    return out


def text(rec: str, variant: str, start: float, length: float) -> str:
    """Words of a variant inside the fragment, with their original spelling."""
    out = []
    with (OUT / "transcripts" / f"{rec}__{variant}.jsonl").open(encoding="utf-8") as f:
        for line in f:
            out += [w["w"] for w in json.loads(line)["words"] if start <= w["s"] < start + length]
    return " ".join(out)


def ass_time(t: float) -> str:
    cs = max(0, round(t * 100))
    return f"{cs // 360000}:{cs // 6000 % 60:02d}:{cs // 100 % 60:02d}.{cs % 100:02d}"


def ass_events(words: list[dict], t0: float, per_line: int = 4) -> list[str]:
    """One subtitle event per word: the line of up to `per_line` words with the spoken word highlighted.
    A word stays highlighted until the next word of its line starts (or until its own end, at most 1 s)."""
    events = []
    for i in range(0, len(words), per_line):
        line = words[i:i + per_line]
        for j, w in enumerate(line):
            end = line[j + 1]["s"] if j + 1 < len(line) else min(w["e"], w["s"] + 1.0)
            if end <= w["s"]:
                continue
            txt = " ".join("{\\c&H00FFFF&}" + x["w"] + "{\\c&HFFFFFF&}" if x is w else x["w"] for x in line)
            events.append(f"Dialogue: 0,{ass_time(w['s'] - t0)},{ass_time(end - t0)},W,,0,0,0,,{txt}")
    return events


ASS_HEAD = """[Script Info]
ScriptType: v4.00+
PlayResX: 1280
PlayResY: 720

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, BackColour, Bold, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: W,Arial,52,&H00FFFFFF,&H00000000,&H80000000,-1,1,3,0,2,40,40,60,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
"""


def cut(rec: str, start: float, length: float, dst: Path, ass: str | None = None) -> None:
    src = DATA / "check05" / rec / f"{rec}_full.mp4"
    vf = "scale=-2:720,fps=30" + (f",subtitles={ass}" if ass else "")
    # cwd = output folder: the subtitles filter gets a bare file name, no Windows path escaping
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(start), "-t", str(length), "-i", str(src),
                    "-vf", vf, "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-c:a", "aac",
                    "-b:a", "160k", dst.name], check=True, cwd=dst.parent)


def main() -> None:
    dst = OUT / "samples"
    dst.mkdir(parents=True, exist_ok=True)
    assert shutil.disk_usage(dst).free > 2 * 2 ** 30, "less than 2 GB free"
    recs = sorted({p.stem.split("__")[0] for p in (OUT / "transcripts").glob(f"*__{REF}.jsonl")})
    picks = pick([c for r in recs for c in candidates(r)])

    with (dst / "sheet.csv").open("w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f, delimiter=";")
        head = ["№", "файл", "тип (догадка скрипта)", "запись", "начало, с"]
        for v in SHEET_VARIANTS:
            head += [f"текст {v}", f"оценка {v}: смысл передан / искажён"]
        w.writerow(head + ["заметки"])
        for n, c in enumerate(picks, 1):
            name = f"frag_{n:02d}.mp4"
            cut(c["rec"], c["start"], FRAG, dst / name)
            row = [n, name, c["kind"], c["rec"], int(c["start"])]
            for v in SHEET_VARIANTS:
                row += [text(c["rec"], v, c["start"], FRAG), ""]
            w.writerow(row + [""])

    # two subtitle clips: the first conversation and the first scream, each with two models
    for n, c in enumerate([next(p for p in picks if p["kind"] == k) for k in ("разговор", "крик")], 1):
        for v in SUBS_VARIANTS:
            words = []
            with (OUT / "transcripts" / f"{c['rec']}__{v}.jsonl").open(encoding="utf-8") as f:
                for line in f:
                    seg = [x for x in json.loads(line)["words"] if c["start"] <= x["s"] < c["start"] + SUBS_LEN]
                    for i in range(0, len(seg), 4):  # lines never cross a segment border
                        words.append(seg[i:i + 4])
            ass = dst / "subs_tmp.ass"
            ass.write_text(ASS_HEAD + "\n".join(e for line in words for e in ass_events(line, c["start"])) + "\n",
                           encoding="utf-8")
            cut(c["rec"], c["start"], SUBS_LEN, dst / f"subs_{n:02d}_{v.split('__')[0]}.mp4", ass.name)
            ass.unlink()
    (dst / "picks.json").write_text(json.dumps(picks, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"{len(picks)} fragments, sheet and subtitle clips: {dst}")


if __name__ == "__main__":
    main()
