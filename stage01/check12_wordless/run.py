"""Check 12: moments without words. Candidates by loudness bursts (ffmpeg) and by chat bursts
(chat of check 3). Results stay in the data folder; nicknames and chat text are never written out.

  python run.py loudness К1-З3      per-second loudness of the recording -> candidates_loudness.json
  python run.py chat     К1-З3      chat messages per second             -> candidates_chat.json
  python run.py overlap  К1-З3      how many candidates the two methods share
  python run.py spans    К1-З3      spans without speech by the transcript of check 6 -> speechless.json
  add --speechless to loudness, chat and overlap: only bursts inside those spans (candidates_*_speechless.json)
  python run.py frames   К1-З3      one small frame every 5 s of the recording (key frames only, CPU)
  python run.py vlm      К1-З3      local frame model on the spans without speech -> candidates_vlm_speechless.json
  python run.py blind    К1-З3      up to 10 best candidates of every method, mixed -> blind/К1-З3/NN.mp4, sheet.csv
  python run.py rate                the user rates the clips of every recording on a page (common/swipe.py);
                                    the answers go to blind/<recording>/sheet.csv
  python run.py count    К1-З3      after the user rated the clips: how many are good, per method
  python run.py selftest            asserts on the burst picking, no data needed

The frame model is served by llama.cpp, started by hand before `vlm` (the GPU is shared: one measurement at a time):
  llama-server -m Qwen3.5-4B-Q8_0.gguf --mmproj mmproj-Qwen3.5-4B-BF16.gguf -ngl 99 -c 8192 -np 1
               --reasoning off --image-max-tokens 400 --port 8080
"""
import argparse
import base64
import csv
import json
import random
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
from pathlib import Path
from statistics import median

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from common import swipe  # noqa: E402
from common.paths import DATA  # noqa: E402

OUT = DATA / "check12"
BLIND = OUT / "blind"  # <recording>/sheet.csv: what the user marks; `--sheets` gives a trial copy
# both questions after any verdict (the user, 23.12.2026): a good clip can have a flaw, a bad one a good side
FORM = {"title": "Моменты без слов", "group": "Запись", "right": "Годится", "left": "Не годится",
        "closed": "Запись {g} закрыта, можно остановиться", "more": "Следующая запись",
        "groups": [{"key": "good", "title": "Что понравилось", "multi": True, "options": swipe.GOOD},
                   {"key": "bad", "title": "Что не понравилось", "multi": True, "options": swipe.BAD}]}
STAMP = re.compile(r"^\[(\d+):(\d\d):(\d\d)\]")
RMS = re.compile(r"RMS_level=(\S+)")
MUTED_DB = -80.0  # a muted block is digital silence; a quiet scene of a stream stays far above this
TOP = 30          # candidates kept per method per recording (the blind viewing takes up to 10 of them)
GAP = 90          # seconds between two candidates of one method
CLIP = (20, 10)   # candidate window: seconds before and after the burst
# shortcut: chat lag is assumed, not measured; measure it on user-rated moments before the product uses it
CHAT_LAG = 10
SPAN = 10         # seconds without a single word that make a span without speech
TRANSCRIPT = "large-v3__b8"  # the working transcript of check 6
STEP = 5          # seconds between the frames the model sees
WINDOW = sum(CLIP)  # the model looks at spans of the same length as a candidate
SERVER = "http://127.0.0.1:8080/v1/chat/completions"
VIEW = 10         # candidates of one method per recording in the blind viewing
PROMPT = ("These are {n} frames, 5 seconds apart, from a live stream: a video game or the streamer on camera. "
          "The streamer says nothing "
          "during them. Rate from 0 to 100 how well this span would work as a short clip without any words: "
          "something visibly happens (a fight, a kill, a fail, a scare, a funny or spectacular event). "
          "0 means nothing happens: a menu, a loading screen, waiting, a static picture. "
          "Describe what happens in a few words.")
ANSWER = {"type": "json_schema", "json_schema": {"name": "rating", "strict": True, "schema": {
    "type": "object", "properties": {"score": {"type": "integer", "minimum": 0, "maximum": 100},
                                     "what": {"type": "string", "maxLength": 200}}, "required": ["score", "what"]}}}
METHODS = {  # smoothing window and background window (seconds each side of the second)
    "loudness": {"smooth": 3, "background": 300},
    "chat": {"smooth": 20, "background": 600},
}


def hms(t: int) -> str:
    return f"{t // 3600}:{t % 3600 // 60:02d}:{t % 60:02d}"


def recording(label: str) -> Path:
    return DATA / "check05" / label / f"{label}_full.mp4"


def loudness_series(label: str) -> list:
    """RMS level in dB for every second of the recording; None where the sound is muted."""
    cache = OUT / label / "loudness_1s.json"
    if cache.exists():
        return json.loads(cache.read_text())
    cmd = ["ffmpeg", "-v", "error", "-i", str(recording(label)), "-vn", "-af",
           "aresample=8000,aformat=channel_layouts=mono,asetnsamples=n=8000:p=0,"
           "astats=metadata=1:reset=1,ametadata=print:key=lavfi.astats.Overall.RMS_level:file=-",
           "-f", "null", "-"]
    out = subprocess.run(cmd, capture_output=True, text=True, check=True).stdout
    series = []
    for v in RMS.findall(out):
        db = float(v) if v not in ("-inf", "nan") else -200.0
        series.append(None if db < MUTED_DB else round(db, 1))
    if not series:
        sys.exit(f"{label}: ffmpeg returned no loudness values")
    cache.parent.mkdir(parents=True, exist_ok=True)
    cache.write_text(json.dumps(series))
    return series


def chat_series(label: str) -> list:
    """Messages per second of the recording; a line without a stamp continues the previous message."""
    path = DATA / "check03" / label / f"{label}_chat_d1.txt"
    stamps = []
    for line in path.read_text(encoding="utf-8").splitlines():
        m = STAMP.match(line)
        if m:
            stamps.append(int(m.group(1)) * 3600 + int(m.group(2)) * 60 + int(m.group(3)))
    series = [0] * (max(stamps) + 1)
    for t in stamps:
        series[t] += 1
    return series


def gaps(words: list, end: float, min_len: float = SPAN) -> list:
    """Spans of at least min_len seconds with no word in them; words are (start, end) pairs."""
    spans, last = [], 0.0
    for s, e in sorted(words) + [(end, end)]:
        if s - last >= min_len:
            spans.append((round(last, 1), round(s, 1)))
        last = max(last, e)
    return spans


def speechless(label: str) -> list:
    path = DATA / "check06" / "transcripts" / f"{label}__{TRANSCRIPT}.jsonl"
    words = [(w["s"], w["e"]) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()
             for w in json.loads(line)["words"]]
    return gaps(words, len(loudness_series(label)))


def spans(label: str):
    found = speechless(label)
    total, seconds = sum(e - s for s, e in found), len(loudness_series(label))
    target = OUT / label / "speechless.json"
    target.write_text(json.dumps({"label": label, "transcript": TRANSCRIPT, "min_len": SPAN, "spans": found}))
    print(f"{label}: {len(found)} spans without speech of {SPAN} s or longer, {total / 3600:.2f} h, "
          f"{total / seconds:.1%} of the recording -> {target.name}")


def windows(spans: list) -> list:
    """Spans without speech cut into pieces of at most WINDOW seconds; a tail shorter than SPAN is dropped."""
    out = []
    for s, e in spans:
        t = s
        while e - t >= SPAN:
            out.append((t, min(t + WINDOW, e)))
            t += WINDOW
    return out


def frame_file(label: str, t: int) -> Path:
    return OUT / label / "frames" / f"{t // STEP + 1:05d}.jpg"  # ffmpeg numbers from 1; frame k shows second (k-1)*STEP


def frames(label: str):
    folder = OUT / label / "frames"
    folder.mkdir(parents=True, exist_ok=True)
    started = time.time()
    # key frames only (Twitch puts one every 2 s): decoding is fast; a frame can be a few seconds off its time
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-skip_frame", "nokey", "-i", str(recording(label)), "-an",
                    "-vf", f"fps=1/{STEP},scale=640:-2", "-q:v", "5", str(folder / "%05d.jpg")], check=True)
    print(f"{label}: {len(list(folder.glob('*.jpg')))} frames, {time.time() - started:.0f} s")


def ask(paths: list) -> dict:
    content = [{"type": "text", "text": PROMPT.format(n=len(paths))}]
    for p in paths:
        data = base64.b64encode(p.read_bytes()).decode()
        content.append({"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + data}})
    body = {"messages": [{"role": "user", "content": content}], "temperature": 0, "max_tokens": 400,
            "response_format": ANSWER}
    req = urllib.request.Request(SERVER, json.dumps(body).encode(), {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=300) as r:
        reply = json.load(r)
    return {**json.loads(reply["choices"][0]["message"]["content"]), "tokens": reply["usage"]["prompt_tokens"]}


def vlm(label: str):
    """Rates every window without speech; answers are kept, so a stopped run goes on from where it was.
    After a change of the transcript, the frames or the prompt delete vlm_windows.jsonl: old answers would be reused."""
    log = OUT / label / "vlm_windows.jsonl"
    done = {}
    if log.exists():
        done = {r["start"]: r for r in map(json.loads, log.read_text(encoding="utf-8").splitlines())}
    todo = [w for w in windows(speechless(label)) if w[0] not in done]
    started = time.time()
    with open(log, "a", encoding="utf-8") as f:
        for s, e in todo:
            shots = [p for t in range(-(-int(s) // STEP) * STEP, int(e), STEP) if (p := frame_file(label, t)).exists()]
            if not shots:
                continue
            row = {"start": s, "end": e, "frames": len(shots), **ask(shots)}
            f.write(json.dumps(row, ensure_ascii=False) + "\n")
            f.flush()
            done[s] = row
    spent = time.time() - started
    seconds = len(loudness_series(label))
    middle = {min(seconds - 1, int((r["start"] + r["end"]) / 2)): r for r in done.values()}
    scores = [middle[t]["score"] if t in middle else None for t in range(seconds)]
    rows = []
    for t in peaks(scores, seed=12):
        r = middle[t]  # the clip is exactly the piece the model saw
        rows.append({"t": t, "hms": hms(t), "start": r["start"], "end": r["end"], "score": r["score"], "what": r["what"]})
    result = {"label": label, "method": "vlm", "params": {"step": STEP, "window": WINDOW, "gap": GAP, "top": TOP,
                                                         "speechless_min": SPAN, "prompt": PROMPT},
              "seconds": seconds, "windows": len(done), "candidates": rows}
    (OUT / label / "candidates_vlm_speechless.json").write_text(json.dumps(result, ensure_ascii=False, indent=1),
                                                                encoding="utf-8")
    print(f"{label} vlm: {len(done)} windows rated ({len(todo)} in this run, {spent:.0f} s, "
          f"{sum(r['frames'] for r in done.values())} frames), {len(rows)} candidates")
    if todo:
        with open(OUT / "vlm_runs.jsonl", "a", encoding="utf-8") as f:
            f.write(json.dumps({"label": label, "windows": len(todo), "seconds": round(spent, 1),
                                "recording_seconds": seconds, "at": time.strftime("%Y-%m-%d %H:%M:%S")}) + "\n")


def fit(event: float, span: tuple) -> tuple:
    """The candidate window inside its span without speech: as long as the span allows, WINDOW at most,
    and around the event."""
    s, e = span
    length = min(WINDOW, e - s)
    start = min(max(event - CLIP[0], s), e - length)
    return round(start, 1), round(start + length, 1)


def smooth_mean(series: list, w: int) -> list:
    """Mean of the last w seconds; None while any of them is muted."""
    out = []
    for i in range(len(series)):
        win = series[max(0, i - w + 1):i + 1]
        out.append(None if None in win else sum(win) / len(win))
    return out


def burst_scores(series: list, smooth: int, background: int, poisson: bool) -> list:
    """How far each second stands above its own surroundings (the local median), None where muted.
    loudness: dB above the background; chat (poisson): deviations of a count from the background rate."""
    s = smooth_mean(series, smooth)
    scores = []
    for i, v in enumerate(s):
        if v is None:
            scores.append(None)
            continue
        around = [x for x in s[max(0, i - background):i + background + 1] if x is not None]
        base = median(around)
        scores.append((v - base) / ((base + 1.0 / smooth) ** 0.5) if poisson else v - base)
    return scores


def peaks(scores: list, gap: int = GAP, top: int = TOP, seed: int = None) -> list:
    """Highest positive scores first, no two closer than gap seconds; returned in time order.
    Equal scores: the earliest first, or in random order when a seed is given (the frame model gives many)."""
    order = [i for i, v in enumerate(scores) if v is not None and v > 0]
    if seed is not None:
        random.Random(seed).shuffle(order)
    order.sort(key=lambda i: -scores[i])
    kept = []
    for i in order:
        if all(abs(i - k) >= gap for k in kept):
            kept.append(i)
            if len(kept) == top:
                break
    return sorted(kept)


def candidates(label: str, method: str, only_speechless: bool = False):
    p = METHODS[method]
    loud = loudness_series(label)
    series = loud if method == "loudness" else chat_series(label)
    scores = burst_scores(series, p["smooth"], p["background"], poisson=method == "chat")
    lag = CHAT_LAG if method == "chat" else 0
    home = {}  # second -> its span without speech
    if only_speechless:  # the background stays that of the whole recording; only the picking is narrowed
        for span in speechless(label):
            home.update((t + lag, span) for t in range(-int(-span[0] // 1), int(span[1])))
        scores = [v if t in home else None for t, v in enumerate(scores)]
    rows = []
    for t in peaks(scores):
        # with words allowed the window is fixed; without them it must not leave the span, or the clip has speech
        start, end = fit(t - lag, home[t]) if only_speechless else (max(0, t - lag - CLIP[0]), t - lag + CLIP[1])
        row = {"t": t, "hms": hms(t), "start": start, "end": end, "score": round(scores[t], 2)}
        if method == "chat":  # there the loudness method is blind
            row["muted_sound"] = t < len(loud) and loud[t] is None
        rows.append(row)
    muted = sum(v is None for v in loud) / len(loud)
    result = {"label": label, "method": method, "params": {**p, "gap": GAP, "top": TOP, "clip": CLIP, "lag": lag,
                                                  "speechless_min": SPAN if only_speechless else None},
              "seconds": len(series), "muted_share": round(muted, 4), "candidates": rows}
    target = OUT / label / f"candidates_{method}{'_speechless' if only_speechless else ''}.json"
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    top = sorted(rows, key=lambda r: -r["score"])[:5]
    print(f"{label} {method}: {len(series)} s, muted sound {muted:.1%}, {len(rows)} candidates -> {target.name}")
    print("  strongest:", ", ".join(f"{r['hms']} ({r['score']})" for r in top))
    if method == "chat":
        print(f"  on muted sound: {sum(r['muted_sound'] for r in rows)} of {len(rows)}")


def overlap(label: str, suffix: str = ""):
    found = {}
    for path in sorted((OUT / label).glob(f"candidates_*{suffix}.json")):
        d = json.loads(path.read_text(encoding="utf-8"))
        if bool(d["params"].get("speechless_min")) == bool(suffix):
            found[d["method"]] = d["candidates"]
    print(f"{label}: " + ", ".join(f"{m} {len(c)}" for m, c in found.items()))
    for a in found:
        for b in found:
            if a < b:
                shared = sum(any(x["start"] < y["end"] and y["start"] < x["end"] for y in found[b]) for x in found[a])
                print(f"  {a} candidates overlapping a {b} one: {shared}")


def mix(by_method: dict, seed: int = 12) -> list:
    """Up to VIEW best candidates of every method in one shuffled list; a span picked by several methods is
    shown once and counts for each of them."""
    clips, rnd = [], random.Random(seed)
    for method in sorted(by_method):
        pool = list(by_method[method])
        rnd.shuffle(pool)  # equal scores (the frame model gives many) are taken at random, not the earliest first
        for c in sorted(pool, key=lambda c: -c["score"])[:VIEW]:
            same = next((x for x in clips if x["start"] < c["end"] and c["start"] < x["end"]), None)
            if same:
                same["methods"].append(method)
            else:
                clips.append({"start": c["start"], "end": c["end"], "methods": [method]})
    rnd.shuffle(clips)
    return clips


def sheet_rows(path: Path) -> list:
    """Rows of the sheet without the header; a sheet saved by Excel comes back in the Windows code page."""
    raw = path.read_bytes()
    try:
        text = raw.decode("utf-8-sig")
    except UnicodeDecodeError:
        text = raw.decode("cp1251")
    return [r for r in list(csv.reader(text.splitlines(), delimiter=";"))[1:] if r]


def read_marks(path: Path) -> dict:
    return {r[0]: (r[1].strip() if len(r) > 1 else "") for r in sheet_rows(path)}


def touched(path: Path) -> bool:
    """Anything in the sheet besides the clip names: a mark, a note, or another separator after a re-save."""
    return any(not re.fullmatch(r"\d\d\.mp4", "".join(r).strip()) for r in sheet_rows(path))


def blind(label: str):
    by_method = {}
    for path in sorted((OUT / label).glob("candidates_*_speechless.json")):
        d = json.loads(path.read_text(encoding="utf-8"))
        by_method[d["method"]] = d["candidates"]
    clips = mix(by_method)
    folder = OUT / "blind" / label
    folder.mkdir(parents=True, exist_ok=True)
    if (folder / "sheet.csv").exists() and touched(folder / "sheet.csv"):
        sys.exit(f"{label}: sheet.csv is already filled in - a rebuild would erase it; move the folder away first")
    for old in folder.glob("*.mp4"):  # clips of an earlier build with other numbers
        old.unlink()
    for n, c in enumerate(clips, 1):
        c["clip"] = f"{n:02d}.mp4"
        # -c copy: no re-encoding, so the cut starts on a key frame, up to 2 s before the asked second
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(c["start"]), "-i", str(recording(label)),
                        "-t", str(c["end"] - c["start"]), "-c", "copy", str(folder / c["clip"])], check=True)
    with open(folder / "sheet.csv", "w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f, delimiter=";")
        w.writerow(["clip", "good (1 = годится, 0 = не годится)", "note"])
        w.writerows([c["clip"], "", ""] for c in clips)
    # the key lies outside the folder the user opens
    (OUT / "blind" / f"key_{label}.json").write_text(json.dumps(clips, indent=1), encoding="utf-8")
    print(f"{label}: {len(clips)} clips for the blind viewing ({', '.join(f'{m} {min(VIEW, len(c))}' for m, c in sorted(by_method.items()))}) -> {folder}")


def rate_rows() -> dict:
    """Card id -> (recording, its sheet, the row). The id is latin: it goes into the address of the clip."""
    out = {}
    for k, folder in enumerate(sorted(p.parent for p in BLIND.glob("*/sheet.csv"))):
        for r in swipe.read_csv(folder / "sheet.csv")[1:]:
            out[f"{k}-{r[0].strip()[:-4]}"] = (folder.name, folder / "sheet.csv", (r + ["", ""])[:3])
    return out


def rate_answers() -> dict:
    """The note column keeps the ready answers and the free line as "codes | text"; a note written by hand is the text."""
    out = {}
    for cid, (_, _, r) in rate_rows().items():
        if r[1].strip() in ("0", "1"):
            codes, bar, text = r[2].partition("|")
            codes = codes.split() if bar else []
            out[cid] = {"ok": r[1].strip() == "1", "good": [c for c in codes if c in dict(swipe.GOOD)],
                        "bad": [c for c in codes if c in dict(swipe.BAD)], "other": (text if bar else r[2]).strip()}
    return out


def rate_save(cid: str, a: dict) -> None:
    if not isinstance(a.get("ok"), bool):
        raise ValueError("no verdict")
    _, path, row = rate_rows()[cid]
    rows = swipe.read_csv(path)
    codes = [c for k, known in (("good", swipe.GOOD), ("bad", swipe.BAD)) for c in a.get(k, []) if c in dict(known)]
    note = " ".join(codes) + " | " + str(a.get("other", "")).replace("|", "/")
    rows[[r[0] for r in rows].index(row[0])] = [row[0], str(int(a["ok"])), note if note != " | " else ""]
    swipe.backup(path)
    swipe.write_csv(path, rows)


def by_hand() -> list:
    """Rows the page would show as not rated although something is written in them: an answer would erase it."""
    return [c for c, (_, _, r) in rate_rows().items() if r[1].strip() not in ("0", "1") and "".join(r[1:]).strip()]


def rate(a):
    global BLIND
    BLIND = Path(a.sheets) if a.sheets else BLIND
    rows = rate_rows
    if left := by_hand():
        sys.exit(f"marks or notes made by hand in rows without 1 or 0, the page would erase them: {left}")
    swipe.serve(a.port, FORM, lambda: [{"id": c, "group": rec, "video": True} for c, (rec, _, _) in rows().items()],
                rate_answers, rate_save, lambda cid: OUT / "blind" / rows()[cid][0] / (cid.split("-")[1] + ".mp4"))


def count(label: str):
    key = json.loads((OUT / "blind" / f"key_{label}.json").read_text(encoding="utf-8"))
    marks = read_marks(BLIND / label / "sheet.csv")
    if any(marks.get(c["clip"]) not in ("0", "1") for c in key):
        sys.exit(f"{label}: sheet.csv is not filled in completely (1 or 0 for every clip)")
    for method in sorted({m for c in key for m in c["methods"]}):
        mine = [c for c in key if method in c["methods"]]
        print(f"{label} {method}: good {sum(marks[c['clip']] == '1' for c in mine)} of {len(mine)}")


def selftest_rate():
    """The page's answers land in sheet.csv and `count` reads them as before; marks made by hand stay."""
    global BLIND
    real = BLIND
    assert not any("when" in g for g in FORM["groups"])  # both questions after any verdict
    with tempfile.TemporaryDirectory() as tmp:
        BLIND = Path(tmp)
        try:
            for rec, rows in (("К1-З1", [["01.mp4", "1", "сам"], ["02.mp4", "", ""]]), ("К1-З2", [["01.mp4"], ["02.mp4", "", ""]])):
                (BLIND / rec).mkdir()
                swipe.write_csv(BLIND / rec / "sheet.csv", [["clip", "good", "note"], *rows])
            assert list(rate_rows()) == ["0-01", "0-02", "1-01", "1-02"] and all(c.isascii() for c in rate_rows())
            assert rate_answers() == {"0-01": {"ok": True, "good": [], "bad": [], "other": "сам"}} and by_hand() == []
            swipe.write_csv(BLIND / "К1-З2" / "sheet.csv", [["clip", "good", "note"], ["01.mp4", "да"], ["02.mp4", "", "позже"]])
            assert by_hand() == ["1-01", "1-02"]  # the page refuses to start on these
            swipe.write_csv(BLIND / "К1-З2" / "sheet.csv", [["clip", "good", "note"], ["01.mp4"], ["02.mp4", "", ""]])
            rate_save("0-02", {"ok": False, "bad": ["boring", "long", "zz"], "good": ["funny"], "other": "a|b"})
            rate_save("1-01", {"ok": True, "good": ["funny"]})
            rate_save("1-02", {"ok": False})
            assert read_marks(BLIND / "К1-З1" / "sheet.csv") == {"01.mp4": "1", "02.mp4": "0"}  # what `count` reads
            assert swipe.read_csv(BLIND / "К1-З1" / "sheet.csv")[1:] == [["01.mp4", "1", "сам"], ["02.mp4", "0", "funny boring long | a/b"]]
            assert swipe.read_csv(BLIND / "К1-З2" / "sheet.csv")[1:] == [["01.mp4", "1", "funny | "], ["02.mp4", "0", ""]]
            assert rate_answers()["0-02"] == {"ok": False, "good": ["funny"], "bad": ["boring", "long"], "other": "a/b"}
            assert swipe.read_csv(BLIND / "К1-З2" / "sheet.before_swipe.csv")[1:] == [["01.mp4"], ["02.mp4", "", ""]]
            try:
                rate_save("1-02", {})
                raise AssertionError("no verdict must not be saved")
            except ValueError:
                pass
        finally:
            BLIND = real


def selftest():
    flat = [-30.0] * 1000
    flat[400:403] = [-10.0] * 3   # a burst
    flat[420:423] = [-12.0] * 3   # a weaker one inside the gap: dropped
    flat[700:703] = [-15.0] * 3
    flat[800:810] = [None] * 10   # muted block: never a candidate, never poisons the background
    sc = burst_scores(flat, 3, 300, poisson=False)
    assert peaks(sc, gap=90, top=5) == [402, 702], peaks(sc, gap=90, top=5)
    assert sc[805] is None and sc[402] == 20.0
    assert peaks(sc, gap=10, top=1) == [402]
    loud_scene = [-30.0] * 300 + [-10.0] * 700  # a steady loud scene is background, not a burst
    assert peaks(burst_scores(loud_scene, 3, 100, poisson=False), gap=90, top=5) == []
    chat = [0] * 2000
    for t in range(1000, 1020):
        chat[t] = 3
    got = peaks(burst_scores(chat, 20, 600, poisson=True), gap=90, top=3)
    assert got == [1019], got
    assert hms(3725) == "1:02:05"
    assert gaps([(5, 6), (30, 31), (31, 50), (40, 41), (55, 56)], 100) == [(6, 30), (56, 100)]
    assert windows([(0, 12), (100, 170), (200, 235), (300, 309)]) == [(0, 12), (100, 130), (130, 160), (160, 170),
                                                                      (200, 230)]
    assert frame_file("x", 0).name == "00001.jpg" and frame_file("x", 14).name == "00003.jpg"
    one = {"a": [{"start": 0, "end": 30, "score": 5}, {"start": 100, "end": 130, "score": 9}],
           "b": [{"start": 110, "end": 140, "score": 1}, {"start": 500, "end": 530, "score": 2}]}
    mixed = sorted(mix(one), key=lambda c: c["start"])
    assert [c["methods"] for c in mixed] == [["a"], ["a", "b"], ["b"]], mixed
    assert fit(50, (0, 100)) == (30, 60) and fit(5, (0, 100)) == (0, 30) and fit(99, (0, 100)) == (70, 100)
    assert fit(112, (100.5, 115.5)) == (100.5, 115.5)  # a short span is the whole window
    ties = [None, 5, 5, 5, 5, 5, 5, 5, 5]
    assert peaks(ties, gap=1, top=3) == [1, 2, 3] and peaks(ties, gap=1, top=3, seed=12) != [1, 2, 3]
    assert peaks([0, 1, 9, 1], gap=1, top=1, seed=12) == [2]
    sheet = OUT / "selftest_sheet.csv"
    sheet.parent.mkdir(parents=True, exist_ok=True)
    sheet.write_bytes("clip;good;note\r\n01.mp4;1;хорошо\r\n02.mp4\r\n\r\n03.mp4; 0 ;\r\n".encode("cp1251"))
    assert read_marks(sheet) == {"01.mp4": "1", "02.mp4": "", "03.mp4": "0"}, read_marks(sheet)
    assert touched(sheet)
    for text, changed in (("clip;good;note\n01.mp4;;\n02.mp4;;\n", False), ("clip;good;note\n01.mp4;;later\n", True),
                          ("clip,good,note\n01.mp4,1,\n", True)):
        sheet.write_text(text, encoding="utf-8")
        assert touched(sheet) == changed, text
    sheet.unlink()
    selftest_rate()
    assert gaps([], 9) == [] and gaps([], 10) == [(0.0, 10)]
    print("selftest ok")


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["loudness", "chat", "overlap", "spans", "frames", "vlm", "blind", "rate", "count", "selftest"])
    ap.add_argument("label", nargs="?")
    ap.add_argument("--speechless", action="store_true")
    ap.add_argument("--port", type=int, default=swipe.PORTS["wordless"])
    ap.add_argument("--sheets", help="rate, count: another folder with <recording>/sheet.csv (trying the page on a copy)")
    a = ap.parse_args()
    if a.mode == "selftest":
        selftest()
    elif a.mode == "rate":
        rate(a)
    elif not a.label:
        ap.error("label is required")
    elif a.mode == "overlap":
        overlap(a.label, "_speechless" if a.speechless else "")
    elif a.mode == "count":
        BLIND = Path(a.sheets) if a.sheets else BLIND
        count(a.label)
    elif a.mode in ("spans", "frames", "vlm", "blind"):
        {"spans": spans, "frames": frames, "vlm": vlm, "blind": blind}[a.mode](a.label)
    else:
        candidates(a.label, a.mode, a.speechless)
