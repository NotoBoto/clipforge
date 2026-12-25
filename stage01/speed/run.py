"""Threshold 5.2 (plan/STAGE_01.md): the whole processing of one recording in a row, by the scripts of the checks.
Nothing of their logic is here: every step is a script of a check started over a data folder of its own
(CLIPFORGE_STAGE01_DATA, common/paths.py), so the results of the checks are neither read nor written, except for the
inputs `prepare` copies. Rules of the count and the limits: docs/stage01/speed.md, written before the run.

  PY = C:\\dev\\clipforge-data\\tools\\openshorts-venv\\Scripts\\python.exe  (psutil, OpenCV, mediapipe, fontTools)
  PY run.py selftest                       the count alone
  PY run.py rehearse                       the whole chain on a made-up video with made-up answers (fake.py): no video
                                           card, no model, no network; a temporary folder
  PY run.py dry                            models, tools, inputs, disk, ports; nothing is started
  PY run.py prepare --video saved          the folder of the run; the recording and the chat are links to the files of
                                           checks 5 and 3, their time is the one measured then
  PY run.py prepare --video download       the same, but `run` downloads both anew
  PY run.py prepare --minutes 10 --dir speed_2512_try      a trial on the first minutes of the saved recording
  PY run.py run [--dir ...]                ONLY after the user's yes; the same command goes on after a stop
  PY run.py report [--dir ...]             times by step, the threshold, what else was running (numbers alone)
"""
import argparse
import contextlib
import ctypes
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from statistics import median
from unittest import mock

STAGE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(STAGE))
from common.paths import BASE, DATA, DEV, TOOLS  # noqa: E402

REC, TOP = "К1-З1", 10
PY = TOOLS / "openshorts-venv" / "Scripts" / "python.exe"
ASR_PY = TOOLS / "asr-venv" / "Scripts" / "python.exe"
SAFE = "check13_2512"  # language.py looks for its clips in the folder of this name; here it is inside the folder of the run
INPUTS = ("check08/channel_К1.md", "check13/dict/words.tsv", "check13_lang/words_en.tsv", "check15/rub.png")
VIDEO, CHAT = f"check05/{REC}/{REC}_full.mp4", f"check03/{REC}/{REC}_chat_d1.txt"

START_MIB, MAX_MIB, MAX_C = 4000, 11900, 83  # the stops of check 7 (clip_end.py); its start is 4300, too close to the stop with Gemma
COOL = 78  # a step on the video card does not start above it
WAIT, STOPS = 3600, 3  # seconds one step waits for the video card; stops of one step before the run gives up
CORES = list(range(12, 24))  # processor steps: the second half of the Ryzen 5900X, the first is left to the game
LIMIT, HOURS = 8 * 3600, 8
ONE_COPY = 8727  # a local port held while running

# name, kind (net / cpu / gpu), grows with the length of the recording, python, script and its arguments
STEPS = [
    ("video", "net", True, PY, "check05_video/run.py", "video", REC),
    ("chat", "net", True, PY, "check03_chat/run.py", "download", REC),
    ("speech", "gpu", True, ASR_PY, "check06_asr/run.py", "--rec", REC, "--model", "large-v3", "--batch", "8"),
    ("alerts", "cpu", True, PY, "check15_donations/run.py", "scan", REC),
    ("alert-text", "gpu", True, PY, "check15_donations/run.py", "read", REC),
    ("marks", "cpu", True, PY, "check15_donations/run.py", "mark", REC),
    ("select", "gpu", True, PY, "check07_moments/run.py", "find", REC, "--model", "qwen3.5-9b", "--run", "B2d", "--min-len", "20",
     "--chat", "{data}/" + CHAT, "--donations", f"{{data}}/check15/marked/{REC}.jsonl", "--card", "{data}/" + INPUTS[0]),
    ("top", "cpu", False, PY, "speed/run.py", "part", "top"),
    ("layout", "cpu", False, PY, "check09_frame/run.py", "detect"),
    ("render", "cpu", False, PY, "speed/run.py", "part", "render"),
    ("pool", "cpu", False, PY, "check13_safety/run.py", "--dir", SAFE, "pool"),
    ("frames", "cpu", False, PY, "check13_safety/run.py", "--dir", SAFE, "frames"),
    ("look", "gpu", False, PY, "speed/run.py", "part", "look"),
    ("hear", "gpu", False, ASR_PY, "speed/run.py", "part", "hear"),
    ("judge", "gpu", False, PY, "speed/run.py", "part", "judge"),
    ("verdict", "cpu", False, PY, "speed/run.py", "part", "verdict"),
]
NAMES = [s[0] for s in STEPS]
PER_CLIP = NAMES[NAMES.index("top"):]


def read_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def write_json(path: Path, data) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=1), encoding="utf-8")


def read_rows(path: Path) -> list[dict]:
    from check07_moments.run import read_journal  # drops a line torn by a crash
    return read_journal(path)


def add(path: Path, row: dict) -> None:
    with open(path, "a", encoding="utf-8") as f:
        f.write(json.dumps(row, ensure_ascii=False) + "\n")


# ── parts no script of a check can do over a whole recording: each only calls their functions ──

def part_top() -> None:
    """The best clips of the selection -> the input of check 9 (layout) and of check 13 (safety)."""
    clips = read_json(DATA / "check07" / REC / "B2d__qwen3.5-9b.json")["clips"][:TOP]  # the best first
    if not clips:
        sys.exit("the selection gave no clips: there is nothing to render")
    items = [{"id": f"{n:02d}", "rec": REC, "s": c["s"], "e": c["e"]} for n, c in enumerate(clips, 1)]
    write_json(DATA / "check09" / "segments.json", [
        {"id": i["id"], "rec": REC, "start": i["s"], "dur": round(i["e"] - i["s"], 2), "truth": []} for i in items])
    write_json(DATA / "check07" / "sheet.json", items)
    write_json(DATA / SAFE / "sheet" / "key.json", {"clips": {f"{i['id']}.mp4": i["id"] for i in items}})
    print(len(items), "clips,", round(sum(i["e"] - i["s"] for i in items)), "s")


def part_render(codec: str = "x264_veryfast_60") -> None:
    """Checks 9, 10 and 11 in one ffmpeg run per clip: layout, encoder and word subtitles are theirs."""
    sys.path.insert(0, str(STAGE / "check11_engine"))  # subs.py takes `run` of its own folder: before check 10 moves the path
    import subs
    from check10_render import run as render
    from check15_donations.run import load_words
    work, clips = DATA / "check10", DATA / "check07" / REC / "clips"
    clips.mkdir(parents=True, exist_ok=True)
    shutil.copytree(TOOLS / "openshorts" / "fonts", work / "fonts", dirs_exist_ok=True)
    width, words = subs.font_width(work / "fonts" / subs.FONT_FILE), load_words(REC)
    for seg in read_json(DATA / "check09" / "detect.json"):
        out, part = clips / f"{seg['id']}.mp4", work / f"part_{seg['id']}.mp4"
        if out.exists():
            continue
        t = time.time()
        said = subs.to_material(words, seg["start"], 0, seg["dur"])
        (work / f"{seg['id']}.ass").write_text(subs.own_ass(said, width), encoding="utf-8")
        pieces = [dict(s) for s in seg["scenes"]]
        pieces[-1]["end"] = seg["dur"] + 1  # as in check 9: the last frames are not lost to rounding
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-ss", str(seg["start"]), "-t", str(seg["dur"]), "-i", str(DATA / VIDEO),
                        "-filter_complex", subs.sc.filtergraph(pieces) + f";[v]ass={seg['id']}.ass:fontsdir=fonts[vs]",
                        "-map", "[vs]", "-map", "0:a", "-map_chapters", "-1", "-map_metadata", "-1",
                        *render.VARIANTS["cpu"][codec], *render.AUDIO, str(part)], cwd=work, check=True)
        os.replace(part, out)
        add(work / "render.jsonl", {"id": seg["id"], "clip_s": seg["dur"], "sec": round(time.time() - t, 1)})


def safety():
    """language.py for the way it was accepted for: the second text by pieces, without the spare English one; no marks here."""
    from check13_safety import language
    language.VARIANTS = {"auto": language.VARIANTS["auto"]}
    language.s.read_sheet = lambda *_a: {}  # nobody has marked these clips: both texts of each are asked
    return language


def part_look() -> None:
    lang = safety()
    lang.s.gpu(argparse.Namespace(marked=False, models=[]))  # the frame model alone


def part_hear() -> None:
    safety().asr(None)


def part_judge() -> None:
    safety().gpu(None)  # the second texts are there: only the language model is left, one load for both texts


def findings():
    """All parts together: frames, both texts, the donations by the word lists alone (the user's decision of 25.12.2026).
    -> check 13, what it ignores, clip -> [(part, what it found, the reply of the model or the alert)]."""
    from check13_safety import donation_text as don
    lang = safety()
    s, ignore = lang.s, tuple(lang.s.FROZEN["ignore"])
    don.RECS = (REC,)
    clips = {c["id"]: c for c in s.read_pool()}
    rules, shown = lang.words(), don.alerts()
    on, (_, seen), (_, second), (_, said) = don.on_screen(clips, shown), s.vlm_journal(), lang.asr_journal("auto"), lang.answers()
    out = {}
    for i, c in clips.items():
        out[i] = []
        for name, t in (("first", c["text"]), ("second", second[i]["text"])):
            reply = said.get(lang.question(c, t))
            out[i].append((name, lang.look(t, reply, rules), reply))
        out[i].append(("frames", {**dict.fromkeys(s.PARTS, set()),
                                  "frames": s.frame_cats([seen[f"{i}:{p.stem}"]["reply"] for p in s.frame_files(c)])}, None))
        for k in on[i]:
            d = set(s.word_hits(f"{shown[k]['header']} {shown[k]['text'] or ''}", rules)) | ({"unparsed"} if shown[k]["text"] is None else set())
            out[i].append(("alert", {**dict.fromkeys(s.PARTS, set()), "alert": d}, shown[k]))
    return s, ignore, out


def part_verdict() -> None:
    s, ignore, found = findings()
    out = {i: any(s.rejected(f, ignore) for _, f, _ in rows) for i, rows in found.items()}
    write_json(DATA / "verdict.json", out)
    print("rejected", sum(out.values()), "of", len(out))


# ── the count: pure functions, covered by selftest ───────────────────────────

def attempts(rows: list[dict], samples: list[dict]) -> dict[str, list[dict]]:
    """Step -> its attempts. One without an end (the PC went down) lasts up to its last sample."""
    out, open_ = {}, {}
    for r in rows:
        if r["k"] == "begin":
            if r["step"] in open_:
                out[r["step"]].append(lost(open_[r["step"]], r["t"], samples))
            open_[r["step"]] = r
            out.setdefault(r["step"], [])
        elif r["k"] == "end":
            open_.pop(r["step"], None)
            out.setdefault(r["step"], []).append(r)
    for step, r in open_.items():
        out[step].append(lost(r, float("inf"), samples))
    return out


def lost(begin: dict, until: float, samples: list[dict]) -> dict:
    t = max((x["t"] for x in samples if x["step"] == begin["step"] and begin["t"] <= x["t"] < until), default=begin["t"])
    return {"step": begin["step"], "sec": t - begin["t"], "code": None, "stopped": "no end written", "t": t}


def finished(tries: list[dict]) -> bool:
    return any(x["code"] == 0 for x in tries)


def count(rows: list[dict], samples: list[dict], pass1: float, audio_s: float, clips: int) -> dict:
    """The threshold is judged by "work": all attempts of all steps, the lost ones too, without the waiting.
    fixed: what does not depend on the length of the recording; in the selection only the first pass depends on it."""
    tries = attempts(rows, samples)
    sec = {n: sum(x["sec"] for x in tries.get(n, [])) for n in NAMES}
    grows = sum(sec[n] for n, _, g, *_ in STEPS if g and n != "select") + pass1
    fixed = sum(sec.values()) - grows
    done = all(finished(tries.get(n, [])) for n in NAMES)
    work, wait = sum(sec.values()), sum(r["sec"] for r in rows if r["k"] == "wait")
    return {"finished": done, "work_s": round(work), "waited_s": round(wait), "with_waiting_s": round(work + wait),
            "passed": work <= LIMIT if done else (False if work > LIMIT else None),  # an unfinished run can only fail
            "grows_s": round(grows), "fixed_s": round(fixed),
            "for_8_hours_s": round(grows * HOURS * 3600 / audio_s + fixed) if done and audio_s else None,
            "per_clip_s": round(sum(sec[n] for n in PER_CLIP) / clips, 1) if done and clips else None, "clips": clips,
            "steps": {n: {"sec": round(sec[n], 1), "attempts": len(tries[n]), "saved": any(x.get("saved") for x in tries[n]),
                          "finished": finished(tries[n]), "peak_mib": max((x.get("peak_mib") or 0 for x in tries[n]), default=0),
                          "max_c": max((x.get("max_c") or 0 for x in tries[n]), default=0),
                          "codes": [x["code"] for x in tries[n]]} for n in NAMES if n in tries}}


# ── the run ──────────────────────────────────────────────────────────────────

def card() -> tuple[int, int, int]:
    """Video memory in use, MiB; temperature; load, %. A failure of nvidia-smi stops the run: no work without the guard."""
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used,temperature.gpu,utilization.gpu", "--format=csv,noheader,nounits"],
                         capture_output=True, text=True, check=True).stdout
    return tuple(int(x) for x in out.splitlines()[0].split(","))


class Others:
    """What the other programs take: the whole PC minus our processes. Sums alone, no names of programs are looked at."""

    def __init__(self, pid=None):
        import psutil
        self.ps, self.pid, self.before = psutil, pid, {}
        psutil.cpu_percent()
        self.t = time.time()

    def look(self) -> dict:
        ps, now, ram = self.ps, {}, 0
        with contextlib.suppress(ps.Error):
            for p in [ps.Process(self.pid), *ps.Process(self.pid).children(recursive=True)] if self.pid else []:
                with contextlib.suppress(ps.Error):
                    now[p.pid], ram = sum(p.cpu_times()[:2]), ram + p.memory_info().rss
        dt, total, used = time.time() - self.t, ps.cpu_percent(), ps.virtual_memory()
        own = 100 * sum(v - self.before.get(k, 0) for k, v in now.items()) / max(dt, 0.01) / ps.cpu_count()
        self.before, self.t = now, time.time()
        return {"cpu": round(max(0, total - own)), "own_cpu": round(own), "ram_mib": round((used.total - used.available - ram) / 2**20),
                "own_ram_mib": round(ram / 2**20)}


def wait_for_card(journal: Path, step: str) -> None:
    """Nothing of others is stopped or unloaded: we wait, and the waiting is counted apart from the work."""
    t, told = time.time(), False
    try:
        while (now := card())[0] > START_MIB or now[1] > COOL:
            if not told:
                print(f"{time.strftime('%H:%M:%S')} {step}: waiting, {now[0]} MiB of video memory in use (the limit is {START_MIB}), {now[1]} C", flush=True)
                told = True
            if time.time() - t > WAIT:
                sys.exit(f"{step}: the video card was busy for {WAIT // 60} minutes; close something or start the same command later, it goes on from here")
            time.sleep(5)
    finally:
        if told:
            add(journal, {"k": "wait", "step": step, "sec": round(time.time() - t, 1), "t": time.time()})


def start(cmd: list, cores: list | None, **kw) -> subprocess.Popen:
    """Below normal priority; the processors are set on this process for a moment, because python.exe of an environment is a
    launcher: set after the start, they could miss the real python it has already started."""
    import psutil
    me = psutil.Process()
    every = me.cpu_affinity()
    me.cpu_affinity(cores or every)
    try:
        return subprocess.Popen(cmd, creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS, **kw)
    finally:
        me.cpu_affinity(every)


def attempt(folder: Path, step: tuple, prefix: list) -> dict:
    """One start of a script under the watch. -> the row of its end."""
    name, kind, _, python, script, *args = step
    journal, samples = folder / "steps.jsonl", folder / "samples.jsonl"
    before = Others()
    time.sleep(3)
    (mib, hot, load), seen = card(), before.look()
    add(journal, {"k": "begin", "step": name, "t": time.time(), "others": {"mib": mib, "gpu": load, "c": hot, **seen}})
    print(f"{time.strftime('%H:%M:%S')} {name}: started", flush=True)
    env = {**os.environ, "CLIPFORGE_STAGE01_DATA": str(folder), "HF_HUB_OFFLINE": "1", "PYTHONUTF8": "1"}
    args = [a.replace("{data}", folder.as_posix()) for a in args]
    t, peak, why = time.time(), mib, None
    with open(folder / "logs" / f"{name}.log", "ab") as log:
        # ffmpeg takes its number of threads from the processors it is allowed
        p = start([str(python), *prefix, str(STAGE / script), *args], CORES if kind == "cpu" else None, env=env, stdout=log, stderr=log)
        try:
            others, next_ = Others(p.pid), 0
            while p.poll() is None and not why:
                mib, c, load = card()
                peak, hot = max(peak, mib), max(hot, c)
                if kind == "gpu" and (mib >= MAX_MIB or c >= MAX_C):
                    why = f"{mib} MiB, {c} C"
                if time.time() >= next_:
                    add(samples, {"t": time.time(), "step": name, "mib": mib, "c": c, "gpu": load, **others.look()})
                    next_ = time.time() + 2
                time.sleep(0.2)
        finally:
            if p.poll() is None:
                subprocess.run(["taskkill", "/F", "/T", "/PID", str(p.pid)], capture_output=True)
                p.wait()
    row = {"k": "end", "step": name, "t": time.time(), "sec": round(time.time() - t, 1), "code": 1 if why else p.returncode,
           "stopped": why, "peak_mib": peak, "max_c": hot}
    add(journal, row)
    print(f"{time.strftime('%H:%M:%S')} {name}: {row['sec']} s, code {row['code']}, up to {peak} MiB, {hot} C" + (f", STOPPED: {why}" if why else ""), flush=True)
    return row


def put_aside(folder: Path, name: str) -> None:
    """A file of a download that was cut short: the scripts of checks 3 and 5 refuse to go over it. Renamed, not deleted."""
    target = folder / {"video": VIDEO, "chat": CHAT}[name]
    if target.exists():
        target.rename(target.with_name(f"{target.name}.cut{int(time.time())}"))


def run(folder: Path, prefix: list = ()) -> None:
    if not (folder / "settings.json").exists():
        sys.exit(f"no {folder.name}: run `prepare` first")
    guard = socket.socket()
    try:
        guard.bind(("127.0.0.1", ONE_COPY))
    except OSError:
        sys.exit("the run is going on already")
    ctypes.windll.kernel32.SetThreadExecutionState(0x80000001)  # the PC does not fall asleep while this process lives
    journal = folder / "steps.jsonl"
    with guard:
        for step in STEPS:
            for n in range(STOPS + 1):
                if finished(attempts(read_rows(journal), []).get(step[0], [])):
                    break
                if n == STOPS:
                    sys.exit(f"{step[0]}: stopped by the guard {STOPS} times; the run gives up, the same command goes on from here")
                if step[1] == "net":
                    put_aside(folder, step[0])
                if step[1] == "gpu":
                    wait_for_card(journal, step[0])
                row = attempt(folder, step, list(prefix))
                if row["code"] and not row["stopped"]:
                    sys.exit(f"{step[0]}: failed, see {folder / 'logs' / (step[0] + '.log')}; the same command starts this step again")
    print("all steps are done: run `report`")


def report(folder: Path) -> dict:
    rows, samples = read_rows(folder / "steps.jsonl"), read_rows(folder / "samples.jsonl")
    found = folder / "check07" / REC / "B2d__qwen3.5-9b.json"
    chosen = read_json(found)["run"] if found.exists() else {}
    sheet = folder / "check07" / "sheet.json"
    res = count(rows, samples, chosen.get("p1_s", 0), read_json(folder / "settings.json")["seconds"], len(read_json(sheet)) if sheet.exists() else 0)
    if read_json(folder / "settings.json")["minutes"]:
        res |= {"trial": True, "passed": None, "for_8_hours_s": None}  # a piece is no measurement of the threshold
    begins = {r["step"]: r["others"] for r in rows if r["k"] == "begin"}
    for name, x in res["steps"].items():
        mine = [s for s in samples if s["step"] == name]
        x["others_before"] = begins.get(name)
        x["others_during"] = {k: [round(median(s[k] for s in mine)), max(s[k] for s in mine)] for k in ("cpu", "ram_mib")} if mine else None
    speech = read_rows(folder / "check06" / "runs.jsonl")
    clips = read_rows(folder / "check10" / "render.jsonl")
    res["inside"] = {"selection": {k: chosen.get(k) for k in ("load_s", "p1_s", "p2_s", "p3_s")},
                     "speech": {k: speech[-1][k] for k in ("load_s", "run_s")} if speech else None,
                     "sound_s": next((read_json(p)["extract_s"] for p in (folder / "check06" / "audio").glob("*.json")), None),
                     "render_s_per_clip_minute": round(60 * sum(c["sec"] for c in clips) / sum(c["clip_s"] for c in clips), 1) if clips else None}
    write_json(folder / "report.json", res)
    print(json.dumps(res, ensure_ascii=False, indent=1))
    return res


# ── before the run ───────────────────────────────────────────────────────────

def saved_seconds() -> dict[str, float]:
    """The times of the downloads of 22.12.2026, from the journals of checks 5 and 3."""
    video = [r for r in read_rows(BASE / "check05" / "runs.jsonl") if r["label"] == REC and r["tag"] == "full" and r["exit"] == 0]
    chat = re.search(rf"{REC} chat d1: exit 0, (\d+) s", (BASE / "check05" / "batch_z1.out").read_text(encoding="utf-8"))
    return {"video": video[-1]["seconds"], "chat": int(chat[1])}


def seconds_of(path: Path) -> float:
    return float(subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(path)],
                                capture_output=True, text=True, check=True).stdout)


def prepare(folder: Path, how: str, minutes: int = 0, video: Path = BASE / VIDEO, chat: Path = BASE / CHAT, saved: dict | None = None) -> None:
    if folder.exists():
        sys.exit(f"{folder} is there already: nothing is written over, name another --dir")
    for name in (*INPUTS, *((VIDEO, CHAT) if how == "saved" else ())):
        (folder / name).parent.mkdir(parents=True, exist_ok=True)
    for name in ("logs", "tmp"):
        (folder / name).mkdir(parents=True)
    for name in INPUTS:
        shutil.copyfile(BASE / name, folder / name)
    if how == "saved":
        saved = saved or saved_seconds()
        if minutes:
            saved = dict.fromkeys(saved, 0)  # the time of the whole download says nothing about a piece
            subprocess.run(["ffmpeg", "-v", "error", "-t", str(minutes * 60), "-i", str(video), "-map", "0:v:0", "-map", "0:a:0", "-c", "copy",
                            "-map_chapters", "-1", str(folder / VIDEO)], check=True)
        else:
            os.link(video, folder / VIDEO)  # a second name of the same file: no space taken, the old name stays
        os.link(chat, folder / CHAT)
        for name, sec in saved.items():
            add(folder / "steps.jsonl", {"k": "end", "step": name, "t": time.time(), "sec": sec, "code": 0, "stopped": None, "saved": True})
    head = subprocess.run(["git", "-C", str(STAGE), "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip()
    write_json(folder / "settings.json", {"video": how, "minutes": minutes, "code": head,
                                          "seconds": seconds_of(folder / VIDEO if how == "saved" else video)})
    print("ready:", folder)


def dry() -> None:
    from check13_safety import language
    from check07_moments import run as moments
    from check13_safety import run as safe
    need = [PY, ASR_PY, moments.SERVER, DEV / "models" / "llm" / moments.MODELS["qwen3.5-9b"], safe.FILES[safe.VLM], safe.MMPROJ, safe.FILES[safe.LLM],
            language.ASR_MODEL / "model.bin", TOOLS / "openshorts" / "fonts" / "Montserrat-ExtraBold.ttf",
            TOOLS / "TwitchDownloaderCLI-1db4f1b" / "TwitchDownloaderCLI.exe", *(BASE / x for x in (*INPUTS, VIDEO, CHAT)),
            *(STAGE / s[4] for s in STEPS)]
    bad = [f"missing {p}" for p in need if not p.exists()]
    bad += [f"{x} is not on PATH" for x in ("ffmpeg", "ffprobe", "nvidia-smi") if not shutil.which(x)]
    offline = {**os.environ, "HF_HUB_OFFLINE": "1", "CUDA_VISIBLE_DEVICES": "-1"}
    for python, code in ((PY, "import cv2, mediapipe, numpy, psutil, fontTools"),
                         (ASR_PY, "from faster_whisper.utils import download_model as d; "
                                  f"d('large-v3', cache_dir={str(DEV / 'models' / 'asr')!r}, local_files_only=True)")):
        if subprocess.run([str(python), "-c", code], env=offline, capture_output=True).returncode:
            bad.append(f"{python.parts[-3]}: {code.split(';')[0]} fails")
    for port in (8706, 8713, 8715, ONE_COPY):  # the servers of checks 7, 13 and 15
        with contextlib.closing(socket.socket()) as s:
            if s.connect_ex(("127.0.0.1", port)) == 0:
                bad.append(f"port {port} is taken")
    length, free = seconds_of(BASE / VIDEO), shutil.disk_usage(BASE).free / 2**30
    size = (BASE / VIDEO).stat().st_size / 2**30
    if free < 2 * size + 25:
        bad.append(f"free {free:.0f} GiB, a download needs {2 * size:.0f} and 20 left over")
    mib, c, load = card()
    print(f"recording {length / 3600:.2f} h, {size:.1f} GiB; free {free:.0f} GiB; measured before {saved_seconds()}")
    print(f"video card now: {mib} MiB, {c} C, {load} %" + ("" if mib <= START_MIB else f" - above {START_MIB}, the run would wait"))
    print("everything is there" if not bad else "\n".join(bad))
    if bad:
        sys.exit(1)


# ── tests ────────────────────────────────────────────────────────────────────

def selftest() -> None:
    assert (START_MIB, MAX_MIB, MAX_C) == (4000, 11900, 83)  # fixed before the trial
    assert [s[0] for s in STEPS if not s[2]] == PER_CLIP
    begin = lambda n, t: {"k": "begin", "step": n, "t": t}  # noqa: E731
    end = lambda n, t, sec, code=0, **k: {"k": "end", "step": n, "t": t, "sec": sec, "code": code, **k}  # noqa: E731
    rows = [end("video", 0, 1000, saved=True), end("chat", 0, 100), begin("speech", 10), begin("speech", 500), end("speech", 700, 200),
            {"k": "wait", "step": "select", "sec": 50, "t": 800}, begin("select", 800), end("select", 830, 30, 1, stopped="x"),
            begin("select", 900), end("select", 1000, 100)]
    samples = [{"step": "speech", "t": t} for t in (12, 60, 501)]
    tries = attempts(rows, samples)
    assert [x["sec"] for x in tries["speech"]] == [50, 200] and not finished(tries["speech"][:1]) and finished(tries["speech"])  # the PC went down at 60
    half = count(rows, samples, 80, 10 * 3600, 0)
    assert half["work_s"] == 1480 and half["waited_s"] == 50 and not half["finished"] and half["passed"] is None and half["for_8_hours_s"] is None, half
    assert half["steps"]["select"]["attempts"] == 2 and half["steps"]["video"]["saved"] and "look" not in half["steps"]
    rest = [n for n in NAMES if n not in ("video", "chat", "speech", "select")]
    full = count(rows + [end(n, 2000, 10) for n in rest], samples, 80, 10 * 3600, 10)
    grows = 1000 + 100 + 250 + 3 * 10 + 80
    assert full["grows_s"] == grows and full["fixed_s"] == 50 + 90 and full["for_8_hours_s"] == round(grows * 0.8 + 140), full
    assert full["finished"] and full["passed"] and full["per_clip_s"] == 9.0
    slow = [end("video", 0, LIMIT + 1)]
    assert count(slow, [], 0, 1, 0)["passed"] is False  # not finished, but over the limit already
    by_hand = subprocess.run([str(PY), __file__, "part", "none"], capture_output=True, text=True,
                             env={k: v for k, v in os.environ.items() if k != "CLIPFORGE_STAGE01_DATA"})
    assert "only started by" in by_hand.stderr, by_hand.stderr
    show = "import psutil, subprocess, sys; p = psutil.Process(); print(p.cpu_affinity(), int(p.nice()), flush=True)"
    child = f"import subprocess, sys; subprocess.run([sys.executable, '-c', {show!r}])"
    for cores in (CORES, None):  # what the processes started by a step get
        got = start([str(PY), "-c", child], cores, stdout=subprocess.PIPE, text=True).communicate()[0].strip()
        assert got == f"{cores or list(range(os.cpu_count()))} {subprocess.BELOW_NORMAL_PRIORITY_CLASS}", got
    print("selftest ok")


def rehearse() -> None:
    """The real scripts, ffmpeg and files over a made-up recording; fake.py stands for the models and their servers."""
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        tmp = Path(tmp)
        video, chat, folder = tmp / "video.mp4", tmp / "chat.txt", tmp / "speed"
        subprocess.run(["ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=0x405060:s=1920x1080:r=30:d=200", "-i", str(BASE / "check15" / "rub.png"),
                        "-f", "lavfi", "-i", "sine=f=300:d=200", "-filter_complex", "[0:v][1:v]overlay=1066:28:enable='between(t,40,50)'[v]", "-map", "[v]",
                        "-map", "2:a", "-c:v", "libx264", "-preset", "ultrafast", "-g", "60", "-c:a", "aac", str(video)], check=True)
        chat.write_text("".join(f"[0:{t // 60:02d}:{t % 60:02d}] a: b\n" for t in range(200)), encoding="utf-8")
        prepare(folder, "saved", 0, video, chat, {"video": 100, "chat": 10})
        # the card: too full before the first start on it, over the limit once inside the selection, then calm
        state = {"wait": 1, "stop": 1}

        def fake_card():
            rows = read_rows(folder / "steps.jsonl")
            if state["wait"] and rows[-1]["step"] == "chat":
                state["wait"] = 0
                return START_MIB + 1, 50, 10
            if state["stop"] and rows[-1]["k"] == "begin" and rows[-1]["step"] == "select":
                state["stop"] = 0
                return MAX_MIB, 50, 10
            return 1000, 50, 10
        with mock.patch.dict(globals(), card=fake_card):
            run(folder, [str(Path(__file__).with_name("fake.py"))])
        with contextlib.redirect_stdout(None):
            res = report(folder)
        assert res["finished"] and res["passed"] and res["waited_s"] >= 5, res
        assert res["steps"]["select"]["attempts"] == 2 and all(res["steps"][n]["attempts"] == 1 for n in NAMES if n != "select"), res["steps"]
        assert res["clips"] and len(list((folder / "check07" / REC / "clips").glob("*.mp4"))) == res["clips"]
        assert len(read_json(folder / "verdict.json")) == res["clips"] and '"speaker": "donation"' in (folder / "check15" / "marked" / f"{REC}.jsonl").read_text(encoding="utf-8")
        for clip in (folder / "check07" / REC / "clips").glob("*.mp4"):
            size = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", str(clip)],
                                  capture_output=True, text=True, check=True).stdout.strip()
            assert size == "1080x1920".replace("x", ","), size
        print("rehearsal ok:", res["clips"], "clips, the seconds mean nothing")


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd", choices=("selftest", "rehearse", "dry", "prepare", "run", "report", "part"))
    ap.add_argument("name", nargs="?", help="of a part; started by `run`")
    ap.add_argument("--dir", default="speed_2512", help="the folder of the run inside the data of stage 1")
    ap.add_argument("--video", choices=("saved", "download"), default="saved")
    ap.add_argument("--minutes", type=int, default=0, help="only the first minutes of the saved recording: a trial")
    a = ap.parse_args()
    if a.minutes and a.video == "download":
        ap.error("--minutes is for the saved recording")
    if a.cmd == "part":
        if DATA == BASE:  # started by hand it would write over the sheet and the segments of checks 7 and 9
            sys.exit("a part is only started by `run`, over the folder of the run")
        from check07_moments.run import low_priority
        low_priority()
        globals()[f"part_{a.name}"]()
    elif a.cmd in ("run", "report"):
        globals()[a.cmd](BASE / a.dir)
    elif a.cmd == "prepare":
        prepare(BASE / a.dir, a.video, a.minutes)
    else:
        globals()[a.cmd]()
