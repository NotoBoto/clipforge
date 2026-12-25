"""Check 18: who speaks when. Nemotron-3-Diarization on NeMo-Speech.cpp (docs/stage01/18_voices.md):
the recording -> RTTM -> a voice for every word of the check 6 transcript. Data stays in the data folder.

  python run.py selftest               the scheme: no model needed
  python run.py diar К1-З5 --limit 300 the first 5 minutes; without --limit the whole recording
  python run.py words К1-З5            voices on the words -> marked/<recording>.jsonl and the numbers
  python run.py chunks К1-З5           the recording in pieces of 5 minutes -> chunks_<recording>/*.rttm
                                       --offline, --onset X: other settings -> chunks_<recording>__offline__onset<X>
  python run.py pyannote К1-З5 --limit 300     the other model, pyannote community-1 -> pyannote_<recording>.rttm
                                       --exclusive: one voice at every moment, --chunks: pieces of 5 minutes
  python run.py compare К1-З5          the numbers of every run without the ratings; changes no file
  python run.py compare К1-З5 --rated chunks_К1-З5__offline     one run against the rated sheet
  python run.py build К1-З5 --run pyannote_К1-З5 --dir pyannote_sheet
                                       20 excerpts for the page by a run of "compare": sheet.json and clips in a
                                       folder of their own, none of them from the first sheet
  python run.py serve                  the page on http://127.0.0.1:8718; answers go to ratings.json
  python run.py result                 the answers against the criterion of the document
                                       serve and result: the first sheet, or another one with --dir
  python run.py mark                   the page where the user marks who speaks in the excerpts rated "no" on both
                                       sheets, on http://127.0.0.1:8718; answers go to voices_gold.json
  python run.py trials К1-З5           the six variants of trials 1 and 2 of the document against the same marks
  python run.py score К1-З5            every run against these marks and the excerpts rated "yes"; no model needed

marked/<recording>.jsonl has the format of check 15: {"s", "e", "text", "speaker"}, speaker is "donation"
or "voice N". The number is only a label of the model: which voice is the streamer is not known.
"""
import argparse
import contextlib
import io
import json
import math
import random
import subprocess
import sys
import tempfile
import threading
import time
import wave
from collections import Counter
from itertools import combinations, groupby
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from check07_moments import run as moments  # noqa: E402
from check18_voices import gold  # noqa: E402
from common import swipe  # noqa: E402
from common.paths import DATA, DEV, TOOLS  # noqa: E402

OUT = DATA / "check18_voices"
EXE = TOOLS / "nemo-speech-0.4.0" / "nemo-speech-0.4.0-windows-x86_64-vulkan" / "bin" / "nemo-speech.exe"
MODEL = DEV / "models" / "diar" / "Nemotron-3-Diarization.q8_0.gguf"
PYANNOTE = TOOLS / "pyannote-venv" / "Scripts" / "python.exe", DEV / "models" / "diar" / "pyannote-community-1"
SHORT = 2  # words: a jump to another voice and back this short is smoothed away
MAX_MIB, MAX_C = 11 * 1024, 83  # video memory in use and GPU temperature above which the run is stopped: the PC once rebooted under load
FAR = 1.0  # seconds: a word further than this from every segment gets no voice; the pause that starts a new line in check 7
AROUND = 30  # seconds each side: the voice around a donation
SHEET, RATINGS = OUT / "sheet.json", OUT / "ratings.json"
SHEETS = {"1": OUT, "2": OUT / "pyannote_sheet"}  # both rated sheets; the key begins the id of an excerpt in GOLD
GOLD = OUT / "voices_gold.json"
# seconds: pieces for a recording with more people than the 8 voices of the model. The overlap is over 90 s, so a
# window of check 7 lies in one piece whole; why 5 minutes: docs/stage01/18_voices.md
CHUNK, CHUNK_STEP = 300, 180
MAX_UNCLEAR = 5  # more excerpts "not clear by ear" than this: no conclusion
MIN_RIGHT, MAX_SPOILED = 9, 4  # the bar of the trials: of the 18 excerpts marked by the user, of the 22 rated "yes"
PRINT_MIN, PRINT_MAX = 1.5, 30  # seconds: the shortest line that has a voice print, the most sound in one print
SEED, CLIP_MIN, CLIP_MAX = 18, 20, 40
PLAN = (("many", 8), ("one", 6), ("any", 6))  # excerpts by what the program hears; the page does not show it
FORM = {"title": "Разделение голосов", "group": "Запись", "right": "Фразы разделены верно", "left": "Нет",
        "groups": [{"key": "bad", "title": "Что не так", "multi": True, "when": False,
                    "options": [["extra", "лишний голос"], ["merged", "два голоса слились"],
                                ["border", "граница не там"], ["unclear", "на слух не понять"]]}]}


# ── scheme: pure functions, covered by selftest ──────────────────────────────

def read_rttm(text: str) -> list[tuple[float, float, str]]:
    rows = [x.split() for x in text.splitlines() if x.startswith("SPEAKER ")]
    return sorted((float(r[3]), float(r[3]) + float(r[4]), r[7]) for r in rows)


def word_voices(words: list[dict], segs: list, late: bool = False) -> tuple[list[str | None], int]:
    """The voice with the largest overlap for every word. A word outside every segment takes the nearest one, but not
    further than FAR: then it stays without a voice (None); how many such words is returned. Of equal voices (people
    talk at once) the voice of the word before; with "late", for a word wholly inside both, the one who talks on longer:
    who broke in and goes on gets the word, a short "uh-huh" inside another's phrase does not."""
    out, lo = [], 0
    for w in words:
        while lo < len(segs) and segs[lo][1] < w["s"] - FAR:
            lo += 1
        over, gap, till, k, end = Counter(), {}, {}, lo, max(w["e"], w["s"] + 0.01)  # the recognizer has words of zero length
        while k < len(segs) and segs[k][0] <= end + FAR:
            common = round(min(end, segs[k][1]) - max(w["s"], segs[k][0]), 3)  # below zero: the distance
            if common > 0:
                over[segs[k][2]] += common
                till[segs[k][2]] = max(segs[k][1], till.get(segs[k][2], 0))
            elif -common <= FAR:
                gap[segs[k][2]] = max(common, gap.get(segs[k][2], common))
            k += 1
        near = over or gap
        before = out[-1] if out else None
        best = max(near.values(), default=None)
        if late and over and best >= round(end - w["s"], 3):
            near = {v: till[v] for v, x in over.items() if x == best}
            best = max(near.values())
        out.append(None if best is None else before if near.get(before) == best else max(near, key=near.get))
    return out, out.count(None)


def smooth(words: list[dict], voices: list[str]) -> list[str]:
    """A run of at most SHORT words between two runs of one other voice takes that voice, from left to right.
    Words without a voice are left alone. A run that is a phrase of its own (a sentence end or a pause on both sides, as in relines) stays: it may be
    a short reply of another person."""
    def cut(i: int) -> bool:
        return words[i - 1]["w"].strip()[-1:] in tuple(".?!…") or words[i]["s"] - words[i - 1]["e"] > 1

    runs = [[v, len(list(g))] for v, g in groupby(voices)]
    at = 0  # index of the first word of a run
    for i in range(1, len(runs) - 1):
        at += runs[i - 1][1]
        if (runs[i][1] <= SHORT and runs[i - 1][0] == runs[i + 1][0] and not {"donation", None} & {runs[i][0], runs[i - 1][0]}
                and not (cut(at) and cut(at + runs[i][1]))):
            runs[i][0] = runs[i - 1][0]
    return [v for v, n in runs for _ in range(n)]


def differs(words: list[dict], voices: list[str], i: int, j: int) -> bool | None:
    """Is the main voice of the words i..j another one than the main voice of the speech around them (no donations).
    None: one of the two has no voice at all."""
    s, e = words[i]["s"] - AROUND, words[j]["e"] + AROUND
    near = Counter(v for k, (w, v) in enumerate(zip(words, voices))
                   if s <= w["s"] and w["e"] <= e and not i <= k <= j and v and w.get("speaker") != "donation")
    own = Counter(v for v in voices[i:j + 1] if v)
    return own.most_common(1)[0][0] != near.most_common(1)[0][0] if near and own else None


def shares(segs: list) -> tuple[dict, float]:
    """Share of the speech time for every voice (together over 1 when they overlap) and the share said by two or more."""
    points = sorted([(s, 1) for s, _, _ in segs] + [(e, -1) for _, e, _ in segs])
    speech = both = n = 0
    for (t, d), (t2, _) in zip(points, points[1:]):
        n += d
        speech += (t2 - t) * (n > 0)
        both += (t2 - t) * (n > 1)
    total = Counter()
    for s, e, v in segs:
        total[v] += e - s
    return {v: x / speech for v, x in total.most_common()}, both / speech


def excerpts(rows: list[dict]) -> list[list[dict]]:
    """Whole lines in a row, 20-40 s, one after another without common lines."""
    out, cur = [], []
    for r in rows:
        if cur and r["e"] - cur[0]["s"] > CLIP_MAX:
            cur = []
        cur.append(r)
        if CLIP_MIN <= r["e"] - cur[0]["s"] <= CLIP_MAX:
            out.append(cur)
            cur = []
    return out


def choose(pieces: list[list[dict]]) -> list[tuple[str, list[dict]]]:
    """PLAN by chance with a fixed seed, no excerpt twice. "one" has no donation: it is one more voice to the ear."""
    rnd, left, out = random.Random(SEED), list(pieces), []
    for kind, n in PLAN:
        heard = [{r["speaker"] for r in p} for p in left]
        fit = [p for p, h in zip(left, heard) if kind == "any" or (several(h) > 1 if kind == "many"
                                                                  else len(h) == several(h) == 1)]
        got = rnd.sample(fit, n)
        out += [(kind, p) for p in got]
        left = [p for p in left if p not in got]
    rnd.shuffle(out)
    return out


def page_lines(piece: list[dict]) -> list[list]:
    """[label, text, start, end] with seconds from the start of the clip; voices are numbered anew."""
    names = {"donation": "ДОНАТ", None: "БЕЗ МЕТКИ"}
    for r in piece:
        names.setdefault(r["speaker"], f"ГОЛОС {len(names) - 1}")
    t = piece[0]["s"]
    return [[names[r["speaker"]] + ":", r["text"], round(r["s"] - t, 2), round(r["e"] - t, 2)] for r in piece]


def starts(length: float) -> list[int]:
    """Starts of the pieces; the last one reaches the end of the recording."""
    return [k * CHUNK_STEP for k in range(max(0, math.ceil((length - CHUNK) / CHUNK_STEP)) + 1)]


def pick(pieces: list[dict], s: float, e: float) -> dict:
    """The piece {"s", "e", "at": index of its first word, "voices"} with its middle nearest to the middle of s..e."""
    return min(pieces, key=lambda p: abs(p["s"] + p["e"] - s - e))


def pieces_of(words: list[dict], rttms: dict, size: float, late: bool = False) -> list[dict]:
    """{start of a piece: its segments, seconds from that start} -> pieces for pick()."""
    out = []
    for t, segs in sorted(rttms.items()):
        idx = [i for i, w in enumerate(words) if t <= w["s"] < t + size]
        if idx:  # a silent piece has no words to give a voice to
            voices = word_voices(words[idx[0]:idx[-1] + 1], [(s + t, e + t, v) for s, e, v in segs], late)[0]
            out.append({"s": t, "e": t + size, "at": idx[0], "voices": voices})
    return out


def final(words: list[dict], voices: list[str]) -> list[str]:
    """Donations over voices, then smoothing."""
    return smooth(words, ["donation" if w.get("speaker") == "donation" else v for w, v in zip(words, voices)])


def other_voice(words: list[dict], pieces: list[dict], i: int, j: int) -> bool | None:
    """differs() inside the piece of the words i..j; numbers of words are those of the recording."""
    p = pick(pieces, words[i]["s"], words[j]["e"])
    return differs(words[p["at"]:p["at"] + len(p["voices"])], p["voices"], i - p["at"], j - p["at"])


def inside(words: list[dict], pieces: list[dict], s: float, e: float) -> list[str]:
    """Final voices of the words that start in s..e, by the piece picked for this time."""
    p = pick(pieces, s, e)
    return [v for w, v in zip(words[p["at"]:], p["final"]) if s <= w["s"] < e]


def several(voices) -> int:
    """How many voices: donations and words without a voice are not counted."""
    return len(set(voices) - {"donation", None})


def shown(words: list[dict], item: dict) -> list[str]:
    """The voices of an excerpt as the user saw them: the lines of the sheet taken apart into words again."""
    ws, out = iter(w for w in words if w["s"] >= item["s"]), []
    for label, text, *_ in item["lines"]:
        said = next(ws)["w"].strip()
        n = 1
        while said != text and len(said) < len(text):
            said, n = f"{said} {next(ws)['w'].strip()}", n + 1
        if said != text:
            raise ValueError(f"{item['id']}: the sheet does not match the transcript")
        out += [{"ДОНАТ:": "donation", "БЕЗ МЕТКИ:": None}.get(label, label)] * n
    return out


def changes(before: list[list], after: list[list]) -> tuple[int, int, int]:
    """Of the same excerpts cut in two ways (renumber): more voices, fewer voices, words split otherwise."""
    n = [(several(b), several(a)) for b, a in zip(before, after)]
    return sum(a > b for b, a in n), sum(a < b for b, a in n), sum(b != a for b, a in zip(before, after))


def renumber(voices: list[str]) -> list:
    """Voices by the order they come in: two ways to split the same words are equal when these lists are."""
    names = {"donation": "donation", None: None}
    return [names.setdefault(v, len(names)) for v in voices]


def verdict(sheet: list[dict], marks: dict) -> tuple[list[tuple[str, int, int, bool]], str]:
    """The criterion of docs/stage01/18_voices.md -> [(rule, how many, of how many, kept)], the conclusion."""
    left = [x for x in sheet if x["id"] not in marks]
    if left:
        return [], f"no conclusion: {len(left)} excerpts without an answer"
    bad = {x["id"]: [] if marks[x["id"]]["ok"] else marks[x["id"]].get("bad", []) for x in sheet}
    unclear = [i for i, b in bad.items() if "unclear" in b]
    if len(unclear) > MAX_UNCLEAR:
        return [], f"no conclusion: {len(unclear)} excerpts not clear by ear"
    known = [x for x in sheet if x["id"] not in unclear]
    several = [x["id"] for x in known if len({r[0] for r in x["lines"]} - {"ДОНАТ:", "БЕЗ МЕТКИ:"}) > 1]
    one = [x["id"] for x in known if x["id"] not in several]
    right, extra = sum(marks[i]["ok"] for i in several), sum("extra" in bad[i] for i in several)
    merged = sum("merged" in bad[i] for i in one)
    rules = [("several voices, split correctly (75 % or more)", right, len(several), right * 4 >= len(several) * 3),
             ("several voices, an extra voice (1/6 or less)", extra, len(several), extra * 6 <= len(several)),
             ("one voice, two merged (1/8 or less)", merged, len(one), merged * 8 <= len(one))]
    return rules, "passed" if all(r[3] for r in rules) else "not passed"


# ── steps ────────────────────────────────────────────────────────────────────

def gpu() -> tuple[int, int]:
    """Video memory in use, MiB, and the temperature; a failure of nvidia-smi stops the run: no work without the guard."""
    r = subprocess.run(["nvidia-smi", "--query-gpu=memory.used,temperature.gpu", "--format=csv,noheader,nounits"],
                       capture_output=True, text=True, check=True)
    mib, c = r.stdout.splitlines()[0].split(",")
    return int(mib), int(c)


def sound(a) -> Path:
    """The sound of the recording or its first seconds."""
    OUT.mkdir(parents=True, exist_ok=True)
    src = DATA / "check06" / "audio" / f"{a.rec}.wav"
    if not a.limit:
        return src
    wav = OUT / f"{a.rec}__{a.limit}s.wav"
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(src), "-t", str(a.limit), "-c", "copy", str(wav)], check=True)
    return wav


def pyannote(a) -> None:
    wav, (python, model) = sound(a), PYANNOTE
    name = "pyannote_" + "exclusive_" * a.exclusive + "chunks_" * a.chunks + wav.stem
    out, cut = OUT / f"{name}.rttm", []
    if a.chunks:
        with wave.open(str(wav)) as w:
            cut = ["--size", str(CHUNK), "--starts", *map(str, starts(w.getnframes() / w.getframerate()))]
        out = OUT / name
        out.mkdir(exist_ok=True)
        for old in out.glob("*.rttm"):
            old.unlink()
    guarded([str(python), "-X", "utf8", str(Path(__file__).with_name("pyannote_run.py")), str(model), str(wav), str(out), *cut,
             *(["--batch", str(a.batch)] if a.batch else []), *(["--exclusive"] if a.exclusive else [])], OUT / f"{name}.log")
    print((OUT / f"{name}.log").read_text(encoding="utf-8").splitlines()[-1])
    if not a.chunks:
        print_shares(out)


def diar(a) -> None:
    wav = sound(a)
    rttm = OUT / f"{wav.stem}.rttm"
    model_run([str(wav), "--preset", "v3-offline", "--recording-id", "rec", "-o", str(rttm)], a.device, OUT / f"{wav.stem}.log")
    print_shares(rttm)


def model_run(args: list[str], device: str, log_file: Path) -> None:
    guarded([str(EXE), "diarize", *args, "--model", str(MODEL), "--device", device, "--format", "rttm", "--force"], log_file)


def guarded(cmd: list[str], log_file: Path) -> None:
    """A model at a low priority; stopped when the video card is too full or too hot."""
    moments.low_priority()  # the child inherits it
    (before, hot), t = gpu(), time.time()
    peak = before
    with open(log_file, "w", encoding="utf-8") as log:
        p = subprocess.Popen(cmd, stdout=log, stderr=log)
        try:
            while p.poll() is None:
                mib, c = gpu()
                peak, hot = max(peak, mib), max(hot, c)
                if mib > MAX_MIB or c > MAX_C:
                    sys.exit(f"stopped: {mib} MiB of video memory in use, {c} C")
                time.sleep(0.2)
        finally:  # never leave the model running
            p.kill()
            p.wait()
    if p.returncode:
        sys.exit(f"the model failed ({p.returncode}): see {log_file}")
    print(f"{time.time() - t:.1f} s; video memory: {before} MiB before, peak {peak} MiB (all programs of the PC); up to {hot} C")


def chunks(a) -> None:
    # --offline is full attention, for 6.6 minutes at most; the preset is the offline mode for a recording of any length
    mode = ["--offline"] if a.offline else ["--preset", "v3-offline"]
    if a.onset:  # speech ends below the second threshold: left above the first one it would cut the speech at once
        mode += ["--onset", str(a.onset), "--offset", str(a.onset)]
    name = f"chunks_{a.rec}" + "__offline" * a.offline + (f"__onset{a.onset}" if a.onset else "")
    src, out = DATA / "check06" / "audio" / f"{a.rec}.wav", OUT / name
    with wave.open(str(src)) as w:
        length = w.getnframes() / w.getframerate()
    out.mkdir(parents=True, exist_ok=True)
    for old in out.glob("*.rttm"):  # answers for another CHUNK_STEP would mix with the new ones
        old.unlink()
    with tempfile.TemporaryDirectory(dir=OUT) as tmp:  # 10 MB of sound a piece: only for the time of the run
        for t in starts(length):
            subprocess.run(["ffmpeg", "-v", "error", "-ss", str(t), "-t", str(CHUNK), "-i", str(src), "-c", "copy",
                            str(Path(tmp) / f"{t:06}.wav")], check=True)
        model_run([tmp, *mode, "--output-dir", str(out), "-c", "1"], a.device, OUT / f"{name}.log")
    print(f"{len(starts(length))} pieces, {len(list(out.glob('*.rttm')))} answers")


def print_shares(rttm: Path) -> None:
    by, both = shares(read_rttm(rttm.read_text(encoding="utf-8")))
    print(f"{len(by)} voices, share of the speech time: {', '.join(f'{v} {x:.1%}' for v, x in by.items())}; at once {both:.1%}")


def donations(rec: str, ws: list[dict], pieces: list[dict]) -> None:
    """The answer is known beforehand: a donation is read by a synthesizer, not by the person who speaks around it."""
    alerts = json.loads((DATA / "check15" / f"alerts_{rec}.json").read_text(encoding="utf-8"))
    spans = [x["words"] for x in alerts if x["words"]]

    got = [other_voice(ws, pieces, i, j) for i, j in spans]
    # the same question about plain speech of the same length: how often "another voice" comes by chance
    rnd, control = random.Random(SEED), []
    while len(control) < 1000:
        i, j = rnd.choice(spans)
        k = rnd.randrange(len(ws) - (j - i))
        if not any(w.get("speaker") for w in ws[k:k + j - i + 1]):
            control.append(other_voice(ws, pieces, k, k + j - i))
    for name, x in (("donations", got), ("plain speech", control)):
        known = [d for d in x if d is not None]
        print(f"{name}: another voice than around in {sum(known)} of {len(known)} ({sum(known) / len(known):.1%}), "
              f"without a voice {len(x) - len(known)}")


def runs(rec: str) -> tuple[list[dict], dict]:
    """Words of the recording and every run on it: {name: pieces with the final voices}."""
    ws = moments.read_words(moments.transcript(rec, None), marked=DATA / "check15" / "marked" / f"{rec}.jsonl")
    ways = {f.stem: pieces_of(ws, {0: read_rttm(f.read_text(encoding="utf-8"))}, ws[-1]["e"] + 1)
            for f in (OUT / f"{rec}.rttm", OUT / f"pyannote_{rec}.rttm") if f.exists()}  # the whole recording at once
    for folder in sorted(x for x in OUT.glob(f"chunks_{rec}*") if x.is_dir()):
        rttms = {int(p.stem): read_rttm(p.read_text(encoding="utf-8")) for p in folder.glob("*.rttm")}
        ways[folder.name] = pieces_of(ws, rttms, CHUNK)
        count = Counter(len({v for _, _, v in x}) for x in rttms.values())
        print(f"{folder.name}: {len(rttms)} pieces, voices in a piece: {dict(sorted(count.items()))}")
    for pieces in ways.values():
        for p in pieces:
            p["final"] = final(ws[p["at"]:p["at"] + len(p["voices"])], p["voices"])
    return ws, ways


def compare(a) -> None:
    ws, ways = runs(a.rec)
    if a.rated:
        return rated(ws, ways[a.rated])
    for way, pieces in ways.items():
        print(f"-- {way}")
        donations(a.rec, ws, pieces)
        got = [inside(ws, pieces, x["s"], x["e"]) for x in moments.windows(moments.relines(ws))]
        print(f"voices in a window of {moments.WINDOW} s: {dict(sorted(Counter(map(several, got)).items()))}; "
              f"words without a voice there {sum(x.count(None) for x in got) / sum(map(len, got)):.1%}")


def rated(ws: list[dict], pieces: list[dict]) -> None:
    """One run against what the user saw and rated."""
    marks, cut = answers(), {}
    for x in json.loads(SHEET.read_text(encoding="utf-8")):
        old = shown(ws, x)
        new = inside(ws, pieces, x["s"], x["e"] + 0.01)[:len(old)]
        assert len(new) == len(old), x["id"]
        both = [k for k, (b, c) in enumerate(zip(old, new)) if b and c]
        cut[x["id"]] = [renumber(old), renumber(new), renumber([old[k] for k in both]), renumber([new[k] for k in both])]
    for name, ids in (("marked as merged", [i for i, m in marks.items() if "merged" in m.get("bad", [])]),
                      ("marked as right", [i for i, m in marks.items() if m["ok"]])):
        more, less, split = changes([cut[i][0] for i in ids], [cut[i][1] for i in ids])
        print(f"{name}: {len(ids)}; more voices in {more}, fewer in {less}, changed {split}, "
              f"of them not only by words left without a voice {changes([cut[i][2] for i in ids], [cut[i][3] for i in ids])[2]}")


def words(a) -> None:
    rttm = OUT / f"{a.rec}.rttm"
    ws = moments.read_words(moments.transcript(a.rec, None), marked=DATA / "check15" / "marked" / f"{a.rec}.jsonl")
    plain = moments.relines(ws)
    raw, lost = word_voices(ws, read_rttm(rttm.read_text(encoding="utf-8")))
    print_shares(rttm)
    print(f"{lost} of {len(ws)} words without a voice")

    donations(a.rec, ws, [{"s": 0, "e": ws[-1]["e"], "at": 0, "voices": raw}])
    mixed = ["donation" if w.get("speaker") == "donation" else v for w, v in zip(ws, raw)]
    done = final(ws, raw)
    print(f"smoothed words: {sum(x != y for x, y in zip(mixed, done))}")
    for w, v in zip(ws, done):
        w["speaker"] = v.replace("speaker_", "voice ") if v else None
    rows = moments.relines(ws)
    print(f"lines: {len(plain)} before, {len(rows)} with voices; another speaker than in the line before: "
          f"{sum(x['speaker'] != y['speaker'] for x, y in zip(rows, rows[1:]))}")
    count = Counter(several(w["speaker"] for w in ws if x["s"] <= w["s"] < x["e"]) for x in moments.windows(rows))
    print(f"voices in a window of {moments.WINDOW} s (donations apart): {dict(sorted(count.items()))}")
    (OUT / "marked").mkdir(exist_ok=True)
    (OUT / "marked" / f"{a.rec}.jsonl").write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in rows), encoding="utf-8")


def fresh(pieces: list[list[dict]], old: list[dict]) -> list[list[dict]]:
    """Excerpts that share no second with those of an older sheet."""
    return [p for p in pieces if all(p[-1]["e"] <= x["s"] or p[0]["s"] >= x["e"] for x in old)]


def build(a) -> None:
    old = json.loads(SHEET.read_text(encoding="utf-8"))
    use_dir(a.dir)
    if SHEET.exists() or RATINGS.exists():
        sys.exit(f"{SHEET.parent} has a sheet or answers: a new sheet would not match them")
    ws, ways = runs(a.rec)
    # shortcut: a run in pieces has voices of its own in every piece; for a sheet of one - an excerpt by its piece
    if len(ways[a.run]) != 1:
        sys.exit("only a run on the whole recording")
    ws = [{**w, "speaker": v} for w, v in zip(ws, ways[a.run][0]["final"], strict=True)]
    sheet = []
    clips = SHEET.parent / "clips"
    clips.mkdir(parents=True, exist_ok=True)
    moments.low_priority()
    for n, (kind, piece) in enumerate(choose(fresh(excerpts(moments.relines(ws)), old))):
        s, e = piece[0]["s"], piece[-1]["e"]
        sheet.append({"id": f"v{n + 1:02}", "rec": a.rec, "kind": kind, "s": s, "e": e, "lines": page_lines(piece)})
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(s), "-to", str(e), "-i", str(DATA / "check05" / a.rec / f"{a.rec}_full.mp4"),
                        # without the chapters of the recording: they would make the clip hours long for a player
                        "-map_chapters", "-1", "-dn", "-vf", "scale=-2:720", "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-c:a", "aac",
                        "-movflags", "+faststart", str(clips / f"v{n + 1:02}.mp4")], check=True)
    swipe.write_json(SHEET, sheet)
    print(f"{len(sheet)} excerpts, {sum(x['e'] - x['s'] for x in sheet) / 60:.1f} min; the program hears several voices in "
          f"{sum(len({r[0] for r in x['lines']} - {'ДОНАТ:', 'БЕЗ МЕТКИ:'}) > 1 for x in sheet)}")


def use_dir(name: str | None) -> None:
    global SHEET, RATINGS
    if name:
        SHEET, RATINGS = OUT / name / "sheet.json", OUT / name / "ratings.json"


def page_cards() -> list[dict]:
    return [{"id": x["id"], "group": x["rec"], "video": True, "note": f"{x['e'] - x['s']:.0f} с", "lines": x["lines"]}
            for x in json.loads(SHEET.read_text(encoding="utf-8"))]


def answers() -> dict:
    return json.loads(RATINGS.read_text(encoding="utf-8")) if RATINGS.exists() else {}


def save(cid: str, answer: dict) -> None:
    if not isinstance(answer.get("ok"), bool):
        raise ValueError("no verdict")
    swipe.write_json(RATINGS, {**answers(), cid: answer})


def serve(a) -> None:
    use_dir(a.dir)
    swipe.serve(a.port, FORM, page_cards, answers, save, lambda cid: SHEET.parent / "clips" / f"{cid}.mp4")


def result(a) -> None:
    use_dir(a.dir)
    rules, conclusion = verdict(json.loads(SHEET.read_text(encoding="utf-8")), answers())
    for name, n, of, kept in rules:
        print(f"{'yes' if kept else 'NO '} {name}: {n} of {of}")
    print(conclusion)


def rated_excerpts() -> list[dict]:
    """The excerpts of both rated sheets with their words and the labels the user saw."""
    out, ws = [], {}
    for key, folder in SHEETS.items():
        marks = json.loads((folder / "ratings.json").read_text(encoding="utf-8"))
        for x in json.loads((folder / "sheet.json").read_text(encoding="utf-8")):
            if x["rec"] not in ws:
                ws[x["rec"]] = moments.read_words(moments.transcript(x["rec"], None), marked=DATA / "check15" / "marked" / f"{x['rec']}.jsonl")
            old = shown(ws[x["rec"]], x)
            own = [w for w in ws[x["rec"]] if w["s"] >= x["s"]][:len(old)]
            out.append({**x, "id": f"{key}-{x['id']}", "sheet": key, "ok": marks[x["id"]]["ok"], "words": own, "old": old,
                        "clip": folder / "clips" / f"{x['id']}.mp4"})
    return out


def mark_cards(items: list[dict]) -> list[dict]:
    """The excerpts rated "no": words with seconds from the start of the clip, lines as the user saw them."""
    out = []
    for x in items:
        if not x["ok"]:
            at, lines = 0, []
            for label, text, *_ in x["lines"]:
                lines.append([at, label.rstrip(":")])
                at += len(text.split())
            words = [[w["w"].strip(), round(w["s"] - x["s"], 2), round(w["e"] - x["s"], 2)] for w in x["words"]]
            # a word of the transcript is one word of the line, or the lines would begin at wrong places
            if at != len(words):
                raise ValueError(f"{x['id']}: words with spaces inside")
            out.append({"id": x["id"], "video": True, "words": words, "lines": lines})
    return out


def marked_voices() -> dict:
    return json.loads(GOLD.read_text(encoding="utf-8")) if GOLD.exists() else {}


def mark(a) -> None:
    items = rated_excerpts()
    cards, clips = mark_cards(items), {x["id"]: x["clip"] for x in items}
    size = {c["id"]: len(c["words"]) for c in cards}

    def keep(cid: str, answer: dict) -> None:
        marks = marked_voices()
        new = gold.accept(marks.get(cid), answer) if gold.valid(answer, size[cid]) else None
        if not new:
            raise ValueError("not an answer of the page, or a page that is behind")
        swipe.write_json(GOLD, {**marks, cid: new})

    print(f"{len(cards)} excerpts, {sum(len(c['lines']) for c in cards)} lines, {sum(size.values())} words, "
          f"{sum(x['e'] - x['s'] for x in items if not x['ok']) / 60:.1f} min")
    swipe.serve(a.port, {"labels": gold.LABELS}, lambda: cards, marked_voices, keep, clips.get, gold.PAGE)


def reference(rec: str) -> tuple[list[dict], dict]:
    """The 40 excerpts and the true voice of every word: {id: labels}."""
    items, marks = [x for x in rated_excerpts() if x["rec"] == rec], marked_voices()
    left = [x["id"] for x in items if not x["ok"] and not marks.get(x["id"], {}).get("done")]
    if left:
        sys.exit(f"no score: {len(left)} excerpts are not marked yet")
    return items, {x["id"]: x["old"] if x["ok"] else gold.by_word(marks[x["id"]]["lines"], len(x["words"])) for x in items}


def report(way: str, items: list[dict], truth: dict, voices: dict) -> tuple[int, int, int]:
    """voices: {id: labels of the run}. Returns how many of the marked are right, how many of the rest are spoiled and
    the words with the right voice in the marked ones."""
    rows = [(x, m) for x in items if (m := gold.measure(truth[x["id"]], voices[x["id"]]))]
    print(f"-- {way}\nall {len(rows)}: {gold.total([m for _, m in rows])}")
    many = [m for _, m in rows if m["many"]]
    print(f"several voices, {len(many)}: {gold.total(many)}")
    hard, easy = ([m for x, m in rows if x["ok"] == ok] for ok in (False, True))
    print(f"marked by the user, {len(hard)}: {gold.total(hard)}\nrated \"yes\", {len(easy)}: {gold.total(easy)}")
    return sum(m["clean"] for m in hard), sum(not m["clean"] for m in easy), sum(m["right"] for m in hard)


def score(a) -> None:
    items, truth = reference(a.rec)
    marks = marked_voices()
    print(f"speech that the transcript lacks: {', '.join(i for i, m in marks.items() if m['missed']) or 'nowhere'}")
    for key in SHEETS:  # the rule against the user: what he rated must come out as he rated it
        own = [(x, gold.measure(truth[x["id"]], x["old"])) for x in items if x["sheet"] == key]
        wrong = [x["id"] for x, m in own if m and m["clean"] != x["ok"]]
        print(f"sheet {key}, the labels the user saw: the rule repeats his verdict in {len(own) - len(wrong)} of {len(own)}"
              + (f", not in {', '.join(wrong)}" if wrong else ""))
    ws, ways = runs(a.rec)
    for way, pieces in ways.items():
        report(way, items, truth, {x["id"]: heard(ws, pieces, x) for x in items})


def heard(ws: list[dict], pieces: list[dict], x: dict) -> list[str]:
    """Voices of a run for the words of an excerpt."""
    return inside(ws, pieces, x["s"], x["e"] + 0.01)[:len(x["words"])]


def lines_of(words: list[dict], voices: list[str]) -> list[dict]:
    """Lines of check 7 by these voices: {"s", "e", "speaker", "i", "j"}, words i..j-1."""
    out, i = [], 0
    for r in moments.relines([{**w, "speaker": v} for w, v in zip(words, voices, strict=True)]):
        n = len(r["text"].split())
        out.append({"s": r["s"], "e": r["e"], "speaker": r["speaker"], "i": i, "j": i + n})
        i += n
    assert i == len(words), "a word with a space inside"
    return out


def spans(lines: list[dict]) -> tuple:
    """What a print is made of: the longest lines from 1.5 s, up to 30 s together, in the order of time; () - no print."""
    left, got = PRINT_MAX, []
    for r in sorted((r for r in lines if r["e"] - r["s"] >= PRINT_MIN), key=lambda r: r["s"] - r["e"]):
        if left > 0:
            got.append((r["s"], round(min(r["e"], r["s"] + left), 3)))
            left -= r["e"] - r["s"]
    return tuple(sorted(got))


class Prints:
    """Voice prints by spans(). near() of prints not made yet is None and remembers them; make() makes them all at once."""

    def __init__(self, rec: str):
        self.rec, self.have, self.want = rec, {}, set()

    def near(self, a: tuple, b: tuple) -> float | None:
        self.want |= {x for x in (a, b) if x not in self.have}
        return None if {a, b} & self.want else sum(p * q for p, q in zip(self.have[a], self.have[b]))

    def make(self) -> bool:
        """False: there was nothing to make."""
        if not self.want:
            return False
        jobs, (python, model) = sorted(self.want), PYANNOTE
        with tempfile.TemporaryDirectory(dir=OUT) as tmp:
            todo, out = Path(tmp) / "jobs.json", Path(tmp) / "prints.json"
            todo.write_text(json.dumps(jobs), encoding="utf-8")
            guarded([str(python), "-X", "utf8", str(Path(__file__).with_name("pyannote_run.py")), str(model),
                     str(DATA / "check06" / "audio" / f"{self.rec}.wav"), str(out), "--prints", str(todo)], OUT / f"prints_{self.rec}.log")
            for job, v in zip(jobs, json.loads(out.read_text(encoding="utf-8")), strict=True):
                size = math.sqrt(sum(x * x for x in v))
                self.have[job] = [x / size for x in v]
        self.want = set()
        return True


def people(lines: list[dict]) -> dict:
    """{voice: its lines}, voices with a print only."""
    by = {}
    for r in lines:
        if r["speaker"] not in ("donation", None):
            by.setdefault(r["speaker"], []).append(r)
    return {v: x for v, x in by.items() if spans(x)}


def merge(words: list[dict], voices: list[str], bar: float, near) -> list[str] | None:
    """Variant 2a: the two nearest voices of a piece become one while they are not further than the bar. None: ask again."""
    while True:
        by = people(lines_of(words, voices))
        pairs = [(near(spans(by[a]), spans(by[b])), a, b) for a, b in combinations(sorted(by), 2)]
        if any(x[0] is None for x in pairs):
            return None
        best = max(pairs, default=(-2,))
        if best[0] < bar:
            return voices
        voices = [best[1] if v == best[2] else v for v in voices]


def recheck(words: list[dict], voices: list[str], i: int, j: int, bar: float, near) -> list[str] | None:
    """Variant 2b: a line of the excerpt (words i..j-1) unlike the rest of its voice and like another voice heard there."""
    lines, out, ask = lines_of(words, voices), list(voices), False
    by = {v: x for v, x in people(lines).items() if v in voices[i:j]}
    for r in lines:
        if r["i"] >= j or r["j"] <= i or r["speaker"] not in by or not spans([r]):
            continue
        rest = spans([x for x in by[r["speaker"]] if x is not r])
        if not rest:
            continue
        own = near(spans([r]), rest)
        others = [(near(spans([r]), spans(x)), v) for v, x in sorted(by.items()) if v != r["speaker"]]
        if own is None or any(x[0] is None for x in others):
            ask = True
        elif own < bar <= max(others, default=(-2,))[0]:
            out[r["i"]:r["j"]] = [max(others)[1]] * (r["j"] - r["i"])
    return None if ask else out


def bar_of(rec: str, ws: list[dict], first: list[dict], second: list[dict], items: list[dict], prints: Prints) -> float:
    """How near a line is to the rest of the same person: 5 % of such pairs lie below the bar. Only windows outside the
    excerpts where two different models hear one voice."""
    pairs = []
    for w in moments.windows(moments.relines(ws)):
        if any(w["s"] < x["e"] and x["s"] < w["e"] for x in items) or not all(
                several(inside(ws, p, w["s"], w["e"])) == 1 for p in (first, second)):
            continue
        inner = [x for x in ws if w["s"] <= x["s"] < w["e"]]
        lines = [r for r in lines_of(inner, inside(ws, first, w["s"], w["e"])) if r["speaker"] not in ("donation", None) and spans([r])]
        pairs += [(spans([r]), spans([x for x in lines if x is not r])) for r in lines if len(lines) > 1]
    alerts = json.loads((DATA / "check15" / f"alerts_{rec}.json").read_text(encoding="utf-8"))
    other = []
    for i, j in (x["words"] for x in alerts if x["words"]):
        around = [w for w in ws if ws[i]["s"] - AROUND <= w["s"] and w["e"] <= ws[j]["e"] + AROUND]
        lines = lines_of(around, [w.get("speaker") for w in around])
        a, b = spans([{"s": ws[i]["s"], "e": ws[j]["e"]}]), spans([r for r in lines if not r["speaker"]])
        other += [(a, b)] if a and b else []
    for x in (*pairs, *other):
        prints.near(*x)
    prints.make()
    same, diff = (sorted(prints.near(*x) for x in y) for y in (pairs, other))
    bar = same[int(len(same) * 0.05)]
    print(f"one person: {len(same)} pairs, median {same[len(same) // 2]:.3f}, 5 % below {bar:.3f}; "
          f"a donation and the speech around it: {len(diff)} pairs, median {diff[len(diff) // 2]:.3f}, largest {diff[-1]:.3f}")
    return bar


def whole_to_pieces(pieces: list[dict], ws: list[dict]) -> list[dict]:
    """A run on the whole recording cut as the runs in pieces are."""
    if len(pieces) > 1:
        return pieces
    out = []
    for t in starts(ws[-1]["e"]):
        idx = [i for i, w in enumerate(ws) if t <= w["s"] < t + CHUNK]
        if idx:
            out.append({"s": t, "e": t + CHUNK, "at": idx[0], "final": pieces[0]["final"][idx[0]:idx[-1] + 1]})
    return out


def best_of(got: dict) -> str:
    """{variant: what report() returned}, in the order of the list -> the best one by the rule of the document."""
    fit = {k: v for k, v in got.items() if v[1] <= MAX_SPOILED} or got
    return max(fit, key=lambda k: (fit[k][0], fit[k][2]))


def trials(a) -> None:
    items, truth = reference(a.rec)
    ws, ways = runs(a.rec)
    read = lambda f: read_rttm(f.read_text(encoding="utf-8"))  # noqa: E731
    folder = lambda name: {int(p.stem): read(p) for p in (OUT / name).glob("*.rttm")}  # noqa: E731
    crowd = read(OUT / f"pyannote_{a.rec}.rttm")
    one = {"1a": pieces_of(ws, folder(f"chunks_{a.rec}__onset0.4"), CHUNK, True),
           "1b": pieces_of(ws, {0: read(OUT / f"pyannote_exclusive_{a.rec}.rttm")}, ws[-1]["e"] + 1, True),
           "1c": pieces_of(ws, folder(f"pyannote_exclusive_chunks_{a.rec}"), CHUNK, True)}
    results = {}

    def tell(name: str, voices: dict) -> None:
        results[name] = report(name, items, truth, voices)
        wrong = Counter()
        for x in items:
            talk = [len({v for s, e, v in crowd if s < w["e"] and w["s"] < e}) > 1 for w in x["words"]]
            wrong += gold.errors(truth[x["id"]], voices[x["id"]], talk)
        print(f"wrong words: {dict(wrong.most_common())}\nright {results[name][0]} of the marked, spoiled {results[name][1]}: "
              f"{'PASSED' if results[name][0] >= MIN_RIGHT and results[name][1] <= MAX_SPOILED else 'not passed'}")

    for name, pieces in one.items():
        for p in pieces:
            p["final"] = final(ws[p["at"]:p["at"] + len(p["voices"])], p["voices"])
        tell(name, {x["id"]: heard(ws, pieces, x) for x in items})
    best = best_of(results)
    print(f"== the best of trial 1: {best}")
    pieces, prints = whole_to_pieces(one[best], ws), Prints(a.rec)
    bar = bar_of(a.rec, ws, ways[f"chunks_{a.rec}__onset0.4"], ways[f"pyannote_{a.rec}"], items, prints)

    def second(x: dict, join: bool, check: bool) -> list[str] | None:
        p = pick(pieces, x["s"], x["e"] + 0.01)
        words, voices = ws[p["at"]:p["at"] + len(p["final"])], p["final"]
        i = next(k for k, w in enumerate(words) if w["s"] >= x["s"])
        j = i + len(x["words"])
        if join:
            voices = merge(words, voices, bar, prints.near)
        if check and voices:
            voices = recheck(words, voices, i, j, bar, prints.near)
        return voices and voices[i:j]

    for name, join, check in (("2a", True, False), ("2b", False, True), ("2c", True, True)):
        voices = {x["id"]: second(x, join, check) for x in items}
        while prints.make():
            voices = {x["id"]: second(x, join, check) for x in items}
        tell(name, voices)


def selftest_mark() -> None:
    """Both sheets -> the page -> answers -> the score, on made-up data."""
    import urllib.error
    import urllib.request
    global SHEETS, GOLD, runs
    real = SHEETS, GOLD, moments.transcript, moments.read_words, runs
    ws = [{"s": i, "e": i + .5, "w": f" w{i}"} for i in range(8)]
    with tempfile.TemporaryDirectory() as tmp:
        SHEETS, GOLD = {"1": Path(tmp) / "a", "2": Path(tmp) / "b"}, Path(tmp) / "voices_gold.json"
        for key, ok in (("1", False), ("2", True)):
            SHEETS[key].mkdir()
            s = 0 if key == "1" else 4
            swipe.write_json(SHEETS[key] / "sheet.json", [{"id": "v01", "rec": "R", "s": s, "e": s + 3.5, "lines": [
                ["ГОЛОС 1:", f"w{s} w{s + 1} w{s + 2}", 0, 2.5], ["ГОЛОС 2:", f"w{s + 3}", 3, 3.5]]}])
            swipe.write_json(SHEETS[key] / "ratings.json", {"v01": {"ok": ok}})
        moments.transcript, moments.read_words = lambda *_: None, lambda *_, **__: ws
        cards = mark_cards(rated_excerpts())
        assert cards == [{"id": "1-v01", "video": True, "lines": [[0, "ГОЛОС 1"], [3, "ГОЛОС 2"]],
                          "words": [["w0", 0, .5], ["w1", 1, 1.5], ["w2", 2, 2.5], ["w3", 3, 3.5]]}]
        serve_, got = swipe.serve, {}
        swipe.serve = lambda _port, *rest: got.update(srv=swipe.server(0, *rest))
        with contextlib.redirect_stdout(io.StringIO()):
            mark(argparse.Namespace(port=0))
        swipe.serve = serve_
        threading.Thread(target=got["srv"].serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{got['srv'].server_address[1]}"
        assert urllib.request.urlopen(url + "/").read().decode() == gold.PAGE
        send = lambda x: urllib.request.urlopen(url + "/rate", json.dumps({"id": "1-v01", "answer": x}).encode())  # noqa: E731
        good = {"lines": [[0, "ГОЛОС 1"], [1, "ГОЛОС 2"]], "missed": True, "done": False, "rev": 1}
        send({**good, "was": 0})
        for bad in ({"lines": [[1, "ГОЛОС 1"]], "was": 1}, {"missed": False, "rev": 1, "was": 0}):  # broken; from a tab that is behind
            try:
                send({**good, **bad})
                raise AssertionError("must be refused")
            except urllib.error.HTTPError as e:
                assert e.code == 409
        assert marked_voices() == {"1-v01": good}
        got["srv"].shutdown()
        got["srv"].server_close()
        try:
            score(argparse.Namespace(rec="R"))
            raise AssertionError("not marked to the end: no score")
        except SystemExit:
            pass
        swipe.write_json(GOLD, {"1-v01": {**good, "done": True}})
        runs = lambda _rec: (ws, {"run": [{"s": 0, "e": 9, "at": 0, "final": list("ABBBAAAA")}]})
        with contextlib.redirect_stdout(io.StringIO()) as said:
            score(argparse.Namespace(rec="R"))
    SHEETS, GOLD, moments.transcript, moments.read_words, runs = real
    lines = said.getvalue().splitlines()
    assert lines[1].endswith("in 1 of 1") and lines[2].endswith("in 1 of 1"), lines
    assert lines[4] == ("all 2: words with the right voice 7 of 8 (87.5%); excerpts without an error 1 of 2; "
                        "with an extra voice 0, with merged voices 1"), lines


def selftest_verdict() -> None:
    two, one = [["ГОЛОС 1:"], ["ГОЛОС 2:"]], [["ГОЛОС 1:"], ["ДОНАТ:"], ["БЕЗ МЕТКИ:"]]  # neither of the two is a voice
    sheet = [{"id": f"v{i}", "lines": two if i < 12 else one} for i in range(20)]
    no = lambda ids, *bad: {f"v{i}": {"ok": False, "bad": list(bad)} for i in ids}  # noqa: E731
    say = lambda *parts: verdict(sheet, {k: v for p in ({f"v{i}": {"ok": True} for i in range(20)}, *parts) for k, v in p.items()})  # noqa: E731
    kept = lambda *parts: [r[3] for r in say(*parts)[0]]  # noqa: E731
    assert say(no([0, 1], "extra"), no([2], "border"), no([12], "merged"))[1] == "passed"  # every limit exactly
    assert [r[1:3] for r in say(no([0, 1], "extra"), no([12], "merged"))[0]] == [(10, 12), (2, 12), (1, 8)]
    assert kept(no(range(4), "border")) == [False, True, True] and kept(no(range(3), "extra")) == [True, False, True]
    assert kept(no([12, 13], "merged")) == [True, True, False] and say(no([12, 13], "merged"))[1] == "not passed"
    assert [r[1:3] for r in say(no([0, 1, 2, 3, 12], "unclear", "extra", "merged"))[0]] == [(8, 8), (0, 8), (0, 7)]
    assert kept(no([0], "unclear"), no([1, 2], "extra")) == [True, False, True]  # 2 of 11 is over 1/6
    assert kept(no([13], "unclear"), no([12], "merged")) == [True, True, False]  # so is 1 of 7 over 1/8
    assert kept(no([0], "unclear"), no([1, 2, 3], "border")) == [False, True, True]  # and 8 of 11 under 75 %
    assert say(no(range(6), "unclear"))[0] == [] and verdict(sheet, {"v0": {"ok": True}})[1].startswith("no conclusion: 19")


def selftest_pieces() -> None:
    assert starts(100) == starts(300) == [0] and starts(301) == [0, 180] and starts(10800)[-1] + CHUNK >= 10800
    ps = [{"s": t, "e": t + CHUNK} for t in starts(10800)]
    for t in range(0, 10800 - 90):  # every window of check 7 lies in the piece picked for it
        p = pick(ps, t, t + 90)
        assert p["s"] <= t and t + 90 <= p["e"]
    ws = [{"s": s, "e": s + 1, "w": "x"} for s in (10, 200, 250, 400)]
    got = pieces_of(ws, {0: [(0, 220, "A"), (220, 300, "B")], 180: [(0, 60, "C"), (60, 300, "D")]}, CHUNK)
    assert [(p["at"], p["voices"]) for p in got] == [(0, ["A", "A", "B"]), (1, ["C", "D", "D"])]  # seconds of a piece
    assert renumber(["C", "D", "donation", "C"]) == renumber(["A", "B", "donation", "A"]) != renumber(["A", "B", "donation", "B"])
    assert final([{**w, "speaker": "donation"} for w in ws[:1]] + ws[1:], list("AABA")) == ["donation", "A", "B", "A"]
    row = [{"s": i, "e": i + .5, "w": "x"} for i in range(100, 110)]
    assert final([{**row[0], "speaker": "donation"}] + row[1:], list("AAABAAAAAA")) == ["donation"] + ["A"] * 9
    far = {"s": 0, "e": 10, "at": 0, "voices": [], "final": []}
    near = {"s": 90, "e": 120, "at": 2, "voices": list("AABBAAAA"), "final": list("AABBAAAA")}  # words 2..9 of the row
    assert other_voice(row, [far, near], 4, 5) is True and other_voice(row, [far, near], 6, 7) is False
    assert inside(row, [far, near], 103, 106) == ["A", "B", "B"]
    assert changes([[1, 1], [1, 1], [1, 2], [1, 2], [1, 1]], [[1, 2], [1, 2], [1, 1], [1, 2], [1, "donation"]]) == (2, 1, 4)


def selftest_shown() -> None:
    ws = [{"s": i, "e": i + .5, "w": f" w{i}"} for i in range(6)]
    item = {"id": "v", "s": 1, "lines": [["ГОЛОС 1:", "w1 w2", 0, 1], ["ДОНАТ:", "w3", 2, 3]]}
    assert shown(ws, item) == ["ГОЛОС 1:"] * 2 + ["donation"]
    try:
        shown(ws, {**item, "s": 2})
        raise AssertionError("another text must be refused")
    except ValueError:
        pass
    assert shown(ws, {"id": "v", "s": 5, "lines": [["БЕЗ МЕТКИ:", "w5", 0, 1]]}) == [None]
    global SHEET, RATINGS
    real = SHEET, RATINGS
    with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()) as said:
        SHEET, RATINGS = Path(tmp) / "sheet.json", Path(tmp) / "ratings.json"
        lines = [["ГОЛОС 1:", "w0 w1 w2", 0, 1]]
        swipe.write_json(SHEET, [{"id": "a", "s": 0, "e": 2.5, "lines": lines}, {"id": "b", "s": 3, "e": 5.5, "lines": [["ГОЛОС 1:", "w3 w4 w5", 0, 1]]}])
        swipe.write_json(RATINGS, {"a": {"ok": False, "bad": ["merged"]}, "b": {"ok": True}})
        rated(ws, [{"s": 0, "e": 6, "at": 0, "final": ["A", "B", "B", "A", "A", None]}])
    SHEET, RATINGS = real
    assert said.getvalue().splitlines() == [
        "marked as merged: 1; more voices in 1, fewer in 0, changed 1, of them not only by words left without a voice 1",
        "marked as right: 1; more voices in 0, fewer in 0, changed 1, of them not only by words left without a voice 0"]
    assert renumber([None, "C", None, "D"]) == [None, 2, None, 3] and several(["A", None, "donation"]) == 1


def selftest(_a) -> None:
    segs = read_rttm("SPEAKER rec 1 4.0 2.0 <NA> <NA> speaker_1 <NA> <NA>\nSPEAKER rec 1 0.5 4.5 <NA> <NA> speaker_0 <NA> <NA>\n")
    assert segs == [(0.5, 5.0, "speaker_0"), (4.0, 6.0, "speaker_1")]
    by, both = shares(segs)
    assert round(by["speaker_0"], 3) == round(4.5 / 5.5, 3) and round(both, 3) == round(1 / 5.5, 3)
    at = lambda *ts: [{"s": s, "e": e, "w": "x"} for s, e in ts]  # noqa: E731
    # just before all speech; plain; both at once -> the voice before; more of the second; zero length; near the end; far
    assert word_voices(at((0, .2), (1, 2), (4.2, 4.6), (4.8, 5.6), (5.7, 5.7), (7, 7.5), (7.1, 8)), segs) == \
        (["speaker_0"] * 3 + ["speaker_1"] * 3 + [None], 1)
    # a word in a gap: the nearest voice, not the one before; far from both: none
    assert word_voices(at((0, 1), (3.5, 3.8), (6, 7)), [(0, 3, "A"), (4, 5, "B"), (9, 10, "B")])[0] == ["A", "B", "B"]
    assert word_voices(at((0, 1), (6.1, 7)), [(0, 3, "A"), (4, 5, "B"), (9, 10, "B")])[0] == ["A", None]
    # one voice on both sides of a word: its nearer segment counts
    assert word_voices(at((3.1, 3.3)), [(0, 3, "A"), (3.5, 4, "B"), (4.1, 5, "A")])[0] == ["A"]
    # both at once: the voice before wins even when the other one comes first in the list
    assert word_voices(at((0, 1), (3, 4)), [(0, 2, "B"), (3, 5, "A"), (3, 5, "B")]) == (["B", "B"], 0)
    # late: who broke in and goes on gets the word, a short word inside another's phrase does not; half a word each: as before
    late = lambda ws, sg: word_voices(at(*ws), sg, True)[0]  # noqa: E731
    assert late([(0, 1), (3, 4)], [(0, 4.5, "A"), (3, 9, "B")]) == ["A", "B"] and late([(0, 1), (3, 4)], [(0, 9, "A"), (3, 4.5, "B")]) == ["A", "A"]
    assert late([(0, 1), (3, 4)], [(0, 5, "B"), (3, 5, "A")]) == ["B", "B"] and late([(0, 1), (3, 5)], [(0, 4, "A"), (4, 9, "B")]) == ["A", "A"]
    selftest_prints()
    d = "donation"
    row = lambda text: [{"s": i, "e": i + .5, "w": w} for i, w in enumerate(text.split())]  # noqa: E731
    even = lambda v: "".join(smooth(row("x " * len(v)), list(v)))  # noqa: E731
    assert [even(v) for v in ("AAABBAAA", "AAABBBAAA", "ABAB", "AABCAA")] == ["AAAAAAAA", "AAABBBAAA", "AAAB", "AABCAA"]
    assert smooth(row("x x x x"), ["A", "A", d, "A"]) == ["A", "A", d, "A"] and smooth(row("x x x"), [d, "A", d]) == [d, "A", d]
    assert smooth(row("x x x"), ["A", None, "A"]) == ["A", None, "A"] and smooth(row("x x x"), [None, "A", None]) == [None, "A", None]
    assert smooth(row("x x? x. x"), list("AABA")) == list("AABA")  # a reply of its own
    assert smooth(row("x x? x x"), list("AABA")) == list("AAAA")  # cut off on one side only
    late = row("x x x x")
    for w in late[2:]:
        w["s"], w["e"] = w["s"] + 5, w["e"] + 5
    assert smooth(late, list("ABAA")) == list("AAAA")
    late[1]["s"], late[1]["e"] = 2.6, 3
    assert smooth(late, list("ABAA")) == list("ABAA")  # a pause on both sides
    talk = at(*((i, i + .5) for i in range(10)))
    assert differs(talk, list("AAAABBAAAA"), 4, 5) is True and differs(talk, list("AAAAAAAAAA"), 4, 5) is False
    assert differs(talk, [None] * 4 + ["B"] + [None] * 4 + ["A"], 3, 5) is True
    assert differs(talk, list("AAAA") + [None] * 2 + list("AAAA"), 4, 5) is None  # nobody is heard in the words asked about
    assert differs(talk, [None] * 6 + ["B", "B", "B", None], 7, 7) is False  # silence around is not another voice
    talk[3]["speaker"] = d
    assert differs(talk[3:6], list("BBB"), 1, 2) is None  # only a donation around: nothing to compare with
    far = at(*((i * 40, i * 40 + 1) for i in range(3)), (41, 42))
    assert differs([far[0], far[1], far[3], far[2]], list("BABB"), 1, 1) is True
    assert differs([far[0], far[1], far[3], far[2]], list("BAAB"), 1, 1) is False  # B is over AROUND seconds away
    rows = [{"s": 10.0 * i, "e": 10.0 * i + 9, "text": str(i), "speaker": "voice 1"} for i in range(200)]
    for i in range(100, 200, 2):
        rows[i]["speaker"] = "voice 2"
    rows[0]["speaker"] = d
    dim = choose(excerpts([{**r, "speaker": None if i % 4 == 1 else r["speaker"]} for i, r in enumerate(rows)]))
    assert all(several(r["speaker"] for r in p) == (2 if k == "many" else 1) for k, p in dim if k != "any")
    got = choose(excerpts(rows))
    assert Counter(k for k, _ in got) == dict(PLAN) and got == choose(excerpts(rows))
    assert len({p[0]["s"] for _, p in got}) == 20 and all(CLIP_MIN <= p[-1]["e"] - p[0]["s"] <= CLIP_MAX for _, p in got)
    assert all(len({r["speaker"] for r in p}) == (2 if k == "many" else 1) for k, p in got if k != "any")
    old = [{"s": 30.0, "e": 49.0}]  # touches lines 3 and 4; an excerpt that ends or starts right there stays
    assert [p[0]["s"] for p in fresh(excerpts(rows[:12]), old)] == [0.0, 60.0, 90.0]
    assert len(fresh(excerpts(rows), [{"s": 29.0, "e": 30.0}])) == len(excerpts(rows))
    piece = [{**rows[0], "speaker": v} for v in ("voice 5", d, "voice 2", "voice 5")]
    assert [x[0] for x in page_lines([{**rows[0], "speaker": None}] + piece[:1])] == ["БЕЗ МЕТКИ:", "ГОЛОС 1:"]
    assert [x[0] for x in page_lines(piece)] == ["ГОЛОС 1:", "ДОНАТ:", "ГОЛОС 2:", "ГОЛОС 1:"]
    assert [x[2:] for x in page_lines(rows[5:7])] == [[0, 9], [10, 19]]  # from the start of the clip
    selftest_pieces()
    selftest_shown()
    selftest_verdict()
    selftest_dir()
    selftest_page()
    gold.selftest()
    selftest_mark()
    print("selftest ok")


def selftest_prints() -> None:
    """Trial 2 on voices that are points on a circle: a print is the mean direction of its lines."""
    ws = [{"s": 2 * i, "e": 2 * i + 1.9, "w": f"w{i}."} for i in range(8)]  # a line each
    turn = [0, 5, 90, 95, 10, 92, 3, 88]  # degrees: two people
    where = {w["s"]: t for w, t in zip(ws, turn)}

    def near(a: tuple, b: tuple) -> float:
        x, y = ([sum(math.cos(math.radians(where[s])) for s, _ in z), sum(math.sin(math.radians(where[s])) for s, _ in z)] for z in (a, b))
        return (x[0] * y[0] + x[1] * y[1]) / math.hypot(*x) / math.hypot(*y)

    assert "".join(merge(ws, list("AABBCBAB"), .8, near)) == "AABBABAB"  # C is A; A and B stay apart
    assert "".join(merge(ws, list("AABBCBAB"), .999999, near)) == "AABBCBAB"
    assert "".join(recheck(ws, list("AABBABBB"), 0, 8, .8, near)) == "AABBABAB"  # the seventh line is A's
    assert "".join(recheck(ws, list("AABBABBB"), 0, 6, .8, near)) == "AABBABBB"  # it is outside the excerpt
    assert "".join(recheck(ws, list("AABBABCB"), 0, 8, .8, near)) == "AABBABCB"  # nothing else of C: left alone
    assert merge(ws, list("AABBCBAB"), .8, lambda *_: None) is None is recheck(ws, list("AABBABBB"), 0, 8, .8, lambda *_: None)
    assert merge(ws, ["A", "donation", None] * 2 + ["A", "A"], 0, near) == ["A", "donation", None] * 2 + ["A", "A"]
    row = lambda *x: [{"s": s, "e": e} for s, e in x]  # noqa: E731
    assert spans(row((0, 1), (5, 25), (30, 45))) == ((5, 25), (30, 40)) and spans(row((0, 1.4))) == ()
    assert best_of({"a": (5, 3, 9), "b": (7, 5, 9), "c": (5, 4, 10)}) == "c" and best_of({"a": (5, 5, 1), "b": (5, 6, 1)}) == "a"
    cut = whole_to_pieces([{"final": list("x" * 400)}], [{"s": i, "e": i + .5, "w": "x"} for i in range(400)])
    assert [(p["s"], p["at"], len(p["final"])) for p in cut] == [(0, 0, 300), (180, 180, 220)]


def selftest_dir() -> None:
    """Another folder means another sheet and other answers; a sheet or answers already there are never replaced."""
    global OUT, SHEET, RATINGS
    real = OUT, SHEET, RATINGS
    with tempfile.TemporaryDirectory() as tmp:
        OUT = Path(tmp)
        first = OUT / "sheet.json"
        swipe.write_json(first, [])
        for name in ("sheet.json", "ratings.json"):
            SHEET, RATINGS = first, OUT / "ratings.json"
            folder = OUT / f"has_{name}"
            folder.mkdir()
            (folder / name).write_text("[]", encoding="utf-8")
            try:
                build(argparse.Namespace(rec="-", run="-", dir=folder.name))
                raise AssertionError("must be refused")
            except SystemExit:
                assert [x.name for x in folder.iterdir()] == [name] and first.read_text(encoding="utf-8") == "[]"
            assert (SHEET, RATINGS) == (folder / "sheet.json", folder / "ratings.json")
        use_dir(None)
        assert SHEET.parent == folder  # no name: nothing is switched
    OUT, SHEET, RATINGS = real


def selftest_page() -> None:
    """The page is blind, an answer is kept, a verdict is needed."""
    import urllib.error
    import urllib.request
    global SHEET, RATINGS
    real = SHEET, RATINGS
    with tempfile.TemporaryDirectory() as tmp:
        SHEET, RATINGS = Path(tmp) / "sheet.json", Path(tmp) / "ratings.json"
        swipe.write_json(SHEET, [{"id": x, "rec": "К1-З5", "kind": "many", "s": 0, "e": 25, "lines": [["ГОЛОС 1:", "т", 0, 2]]} for x in ("v01", "v02")])
        srv = swipe.server(0, FORM, page_cards, answers, save)
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{srv.server_address[1]}"
        items = urllib.request.urlopen(url + "/items").read().decode()
        assert "kind" not in items and "many" not in items, "the page must stay blind"
        for cid, answer in (("v01", {"ok": False, "bad": ["extra"]}), ("v02", {"ok": True})):
            urllib.request.urlopen(url + "/rate", json.dumps({"id": cid, "answer": answer}).encode())
        assert answers() == {"v01": {"ok": False, "bad": ["extra"]}, "v02": {"ok": True}}
        srv.shutdown()
        srv.server_close()
    try:
        save("v01", {})
        raise AssertionError("an answer without a verdict must be refused")
    except ValueError:
        pass
    SHEET, RATINGS = real


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(required=True)
    for fn in (selftest, diar, chunks, pyannote, words, compare, build, serve, result, mark, score, trials):
        s = sub.add_parser(fn.__name__)
        s.set_defaults(fn=fn)
        if fn in (diar, chunks, pyannote, words, compare, build, score, trials):
            s.add_argument("rec")
        if fn in (diar, pyannote):
            s.add_argument("--limit", type=int, default=0, help="only the first seconds")
        if fn in (diar, chunks):
            s.add_argument("--device", default="vulkan:0", help="or cpu")
        if fn is pyannote:
            s.add_argument("--batch", type=int, help="smaller than the 32 of the model, to save video memory")
            s.add_argument("--exclusive", action="store_true", help="one voice at every moment")
            s.add_argument("--chunks", action="store_true", help="pieces of 5 minutes")
        if fn is chunks:
            s.add_argument("--offline", action="store_true", help="full attention instead of the preset")
            s.add_argument("--onset", type=float, help="the threshold of speech, both for its start and its end")
        if fn is compare:
            s.add_argument("--rated", help="a run (its name in the list): only against the rated sheet")
        if fn is build:
            s.add_argument("--run", required=True, help="a run (its name in the list of compare)")
        if fn in (build, serve, result):
            s.add_argument("--dir", required=fn is build, help="folder of a sheet inside the folder of the check")
        if fn in (serve, mark):
            s.add_argument("--port", type=int, default=swipe.PORTS["voices"])
    a = p.parse_args()
    a.fn(a)


if __name__ == "__main__":
    main()
