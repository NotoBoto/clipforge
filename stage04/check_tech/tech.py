"""QP-5: the thresholds of the technical check (TECH-1, 2, 3, 5 and the width of TECH-4) on ready and drawn clips.

  python stage04/check_tech/tech.py selftest
  python stage04/check_tech/tech.py list --run FOLDER ...   the clips, one per moment; later folders win
  python stage04/check_tech/tech.py drawn                   draws the clips with and without errors
  python stage04/check_tech/tech.py run                     measures both sets; goes on where it stopped
  python stage04/check_tech/tech.py report                  numbers only, no names
  python stage04/check_tech/tech.py tune                    after the run: the freeze at other levels, on the same clips
  --run FOLDER[=ANSWERS[=TRANSCRIPTS]]   a data folder; the answers of the swipe page and the folder with transcript.jsonl
                                         and subs, if they lie elsewhere
  --out FOLDER   the results, dist/check_tech by default (ignored by git: ids and paths are inside)

Clips, sheets and transcripts are only read; the base is copied first. Processor only, below normal priority.
The rules of counting and the bar are in docs/stage04/01_tech.md, written before the run.
"""
import argparse
import hashlib
import json
import re
import shutil
import sqlite3
import struct
import subprocess
import sys
from contextlib import closing
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
FONT = ROOT / "src/ClipForge.Engine/Montage/Fonts/Montserrat-ExtraBold.ttf"
BAND = (1000, 280)  # top and height of the place of the subtitles: they change on a frozen picture too
LINE = 1080 - 2 * 120 - 2 * 6  # Style.LineWidth
RULE = {"black": 2.0, "freeze": 10.0, "silence": 5.0, "volume": -40.0, "word": 0.15}  # the specification
GRID = {"black": [0.5, 1, 2, 3], "freeze": [3, 5, 7, 10, 15], "silence": [1, 2, 3, 5, 10], "volume": [-25, -30, -35, -40, -45],
        "word": [0, 0.05, 0.15, 0.3]}
EPS = 0.02  # less than a frame: times in the log are rounded


def call(args: list[str], folder: Path | None = None) -> subprocess.CompletedProcess:
    return subprocess.run(args, cwd=folder, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          creationflags=getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0))


# ── Measuring ────────────────────────────────────────────────────────
def probe(clip: Path) -> dict | None:
    got = call(["ffprobe", "-v", "error", "-show_entries", "stream=codec_type,width,height,avg_frame_rate,duration", "-of", "json", str(clip)])
    return json.loads(got.stdout) if got.returncode == 0 else None


def file_problem(answer: dict | None, seconds: float) -> str:
    """The same as ClipCheck.Problem; '' if nothing."""
    if answer is None:
        return "does not open"
    kinds = {s["codec_type"]: s for s in answer.get("streams", [])}
    if "video" not in kinds or "audio" not in kinds:
        return "no picture" if "video" not in kinds else "no sound"
    video = kinds["video"]
    if (video["width"], video["height"]) != (1080, 1920):
        return "frame size"
    up, down = map(float, video["avg_frame_rate"].split("/"))
    if not down or abs(up / down - 30) >= 0.01:
        return "frame rate"
    return "length" if any(abs(float(s["duration"]) - seconds) > 0.2 for s in kinds.values()) else ""


def spans(log: str, name: str, start: str, end: str, length: float) -> list[list[float]]:
    """Pairs of times of one filter. A span that lasts to the end of the clip has a start only."""
    found = []
    for line in log.splitlines():
        if f"[{name} @" not in line:
            continue
        if got := re.search(rf"{start}: ?(-?[\d.]+)", line):
            found.append([max(0.0, float(got[1])), length])
        if (got := re.search(rf"{end}: ?(-?[\d.]+)", line)) and found:
            found[-1][1] = float(got[1])
    return found


def measure(clip: Path, seconds: float, band: bool = True) -> dict:
    answer = probe(clip)
    out = {"file": file_problem(answer, seconds)}
    if out["file"] in ("does not open", "no picture"):
        return out
    hide = f"drawbox=x=0:y={BAND[0]}:w=iw:h={BAND[1]}:color=black:t=fill," if band else ""
    args = ["ffmpeg", "-hide_banner", "-nostats", "-nostdin", "-threads", "4", "-i", str(clip), "-vf",
            f"{hide}blackdetect@b=d=0.1,freezedetect@f60=n=-60dB:d=1,freezedetect@f50=n=-50dB:d=1"]
    if out["file"] != "no sound":
        args += ["-af", "silencedetect@s70=n=-70dB:d=0.5,silencedetect@s60=n=-60dB:d=0.5,silencedetect@s50=n=-50dB:d=0.5,volumedetect"]
    got = call([*args, "-f", "null", "-"])
    log = got.stderr
    out["decode_errors"] = got.returncode != 0 or bool(re.search(r"Invalid (NAL|data)|error while decoding|corrupt", log, re.I))
    out["black"] = spans(log, "blackdetect@b", "black_start", "black_end", seconds)
    for key in ("f60", "f50"):
        out[key] = spans(log, f"freezedetect@{key}", "freeze_start", "freeze_end", seconds)
    for key in ("s70", "s60", "s50"):
        out[key] = spans(log, f"silencedetect@{key}", "silence_start", "silence_end", seconds)
    mean = re.search(r"mean_volume: (-?[\d.]+|-inf) dB", log)
    out["volume"] = (float(mean[1]) if mean[1] != "-inf" else -99.0) if mean else None
    return out


def longest(found: list[list[float]]) -> float:
    return max((b - a for a, b in found), default=0.0)


def cut_word(words: list[list[float]], border: float) -> float:
    """TECH-5: how deep the border is inside a word: the smaller of its two parts, 0 outside of words."""
    return max((min(border - s, e - border) for s, e in words if s < border < e), default=0.0)


def advance(text: str) -> float:
    """FontWidth.Measure at the size of the style: no kerning."""
    from PIL import ImageFont
    data = FONT.read_bytes()
    tables = {data[at:at + 4]: struct.unpack(">I", data[at + 8:at + 12])[0] for at in range(12, 12 + 16 * struct.unpack(">H", data[4:6])[0], 16)}
    em = struct.unpack(">H", data[tables[b"head"] + 18:tables[b"head"] + 20])[0]
    height = sum(struct.unpack(">HH", data[tables[b"OS/2"] + 74:tables[b"OS/2"] + 78]))
    font = ImageFont.truetype(str(FONT), em)
    return sum(font.getlength(c) for c in text) * 100 / height


def widest(ass: str) -> float:
    """TECH-4: the widest line of a subtitle file, in points, narrowed words counted narrowed."""
    wide = 0.0
    for text in {line.split(",", 4)[4] for line in ass.splitlines() if line.startswith("Dialogue:")}:
        for line in text.split("\\N"):
            scale = re.search(r"\\fscx(\d+)", line)
            wide = max(wide, advance(re.sub(r"\{[^}]*\}", "", line)) * (int(scale[1]) / 100 if scale else 1))
    return wide


def drawn_box(ass: Path, seconds: float, folder: Path) -> list[int]:
    """Where the subtitles really are on a black picture, outline included: left, right, bottom."""
    folder.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(ass, folder / "box.ass")
    shutil.copyfile(FONT, folder / FONT.name)
    log = call(["ffmpeg", "-hide_banner", "-nostats", "-nostdin", "-f", "lavfi", "-i", f"color=black:s=1080x1920:r=5:d={seconds}",
                "-vf", "ass=box.ass:fontsdir=.,format=gray,bbox=min_val=40", "-threads", "4", "-f", "null", "-"], folder).stderr
    boxes = [list(map(int, b)) for b in re.findall(r"x1:(\d+) x2:(\d+) y1:\d+ y2:(\d+)", log)]
    return [min(b[0] for b in boxes), max(b[1] for b in boxes), max(b[2] for b in boxes)] if boxes else []


# ── The clips of the user ────────────────────────────────────────────
def read_run(text: str, order: int, out: Path) -> list[dict]:
    folder, answers, words = [*map(Path, text.split("=")), None, None][:3]
    answers = answers or folder / "rate_clips" / "answers.json"
    copy = out / "base"
    shutil.rmtree(copy, ignore_errors=True)
    copy.mkdir(parents=True)
    for name in ("clipforge.db", "clipforge.db-wal"):  # a copy: opening would write beside the user's base
        if (folder / name).exists():
            shutil.copyfile(folder / name, copy / name)
    with closing(sqlite3.connect(copy / "clipforge.db")) as base:
        rows = base.execute("SELECT id, recording_id, video_path, sheet_path FROM clips").fetchall()
    marks, found = json.loads(answers.read_text(encoding="utf-8")), []
    for cid, recording, video, sheet in rows:
        if cid not in marks or not (folder / video).exists():
            continue
        made = json.loads((folder / sheet).read_text(encoding="utf-8"))
        near = (words or folder) / "recordings" / recording
        found.append({"id": cid, "recording": recording, "order": order, "start": made["start"], "end": made["end"], "ok": marks[cid]["ok"],
                      "clip": str(folder / video), "transcript": str(near / "transcript.jsonl"), "subs": str(near / "subs" / f"{cid}.ass")})
    return found


def one_per_moment(clips: list[dict]) -> list[dict]:
    """Of clips of one recording that overlap by more than half of the shorter only one stays: of the last run, the longest."""
    kept: list[dict] = []
    for c in sorted(clips, key=lambda c: (-c["order"], c["start"] - c["end"], c["id"])):
        if not any(k["recording"] == c["recording"] and min(k["end"], c["end"]) - max(k["start"], c["start"])
                   > min(k["end"] - k["start"], c["end"] - c["start"]) / 2 for k in kept):
            kept.append(c)
    return sorted(kept, key=lambda c: hashlib.sha256(c["id"].encode()).hexdigest())


# ── The drawn clips ──────────────────────────────────────────────────
def cases() -> dict[str, dict]:
    """Name -> what is drawn and what must be found. 20 s long, moving picture with noise, sound, subtitles changing all the time."""
    black = {f"black {d} s, {where}": {"black": (at, d), "want": {"black"} if d >= 2 else set()}
             for d, where, at in [(1.8, "middle", 8), (2.0, "middle", 8), (2.2, "middle", 8), (2.2, "start", 0), (2.2, "end", 17.8)]}
    freeze = {f"freeze {d} s, {where}": {"freeze": (at, d), "want": {"freeze"} if d >= 10 else set()}
              for d, where, at in [(9.8, "middle", 5), (10.0, "middle", 5), (10.2, "middle", 5), (10.2, "start", 0), (10.2, "end", 9.8)]}
    silence = {f"silence {d} s, {where}": {"silence": (at, d), "want": {"silence"} if d >= 5 else set()}
               for d, where, at in [(4.8, "middle", 8), (5.0, "middle", 8), (5.2, "middle", 8), (5.2, "start", 0), (5.2, "end", 14.8)]}
    return {
        "nothing wrong": {"want": set()},
        "dark scene": {"dark": True, "want": set()},
        "still camera with noise": {"still": "noise", "want": set()},
        "still picture, a small thing moves": {"still": "box", "want": set()},
        **black, **freeze, **silence,
        "volume -39 dB": {"volume": -39, "want": set()},
        "volume -41 dB": {"volume": -41, "want": {"volume"}},
        "no sound at all": {"silence": (0, 20), "want": {"silence", "volume"}},
        "no sound track": {"mute": True, "want": {"file"}},
        "1 s shorter than the sheet": {"length": 21, "want": {"file"}},
        "frame 720x1280": {"size": "720:1280", "want": {"file"}},
        "25 frames a second": {"rate": 25, "want": {"file"}},
        "end of the file cut off": {"cut": True, "want": {"file"}},
        "hole inside the file": {"hole": True, "want": set()},  # shown only: no rule names it
    }


WORDS = ["РАЗ", "ДВА", "ТРИ", "ЧЕТЫРЕ", "ПЯТЬ"]


def subtitles(path: Path, line: str | None = None) -> None:
    events = "".join(f"Dialogue: 0,0:00:{n / 2:05.2f},0:00:{(n + 1) / 2:05.2f},W,{line or WORDS[n % 5] + ' ' + WORDS[(n + 1) % 5]}\n" for n in range(40))
    path.write_text("[Script Info]\nScriptType: v4.00+\nPlayResX: 1080\nPlayResY: 1920\nWrapStyle: 2\nScaledBorderAndShadow: yes\n\n[V4+ Styles]\n"
                    "Format: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, Bold, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV\n"
                    "Style: W,Montserrat ExtraBold,100,&H00FFFFFF,&H00000000,0,1,6,0,2,120,120,660\n\n"
                    f"[Events]\nFormat: Layer, Start, End, Style, Text\n{events}", encoding="utf-8")


def draw(name: str, case: dict, folder: Path) -> Path:
    """Two encodings, as in life: the stream by Twitch, then the clip by the program."""
    number = list(cases()).index(name)
    clip, raw = folder / f"{number:02}.mp4", folder / f"{number:02}.raw.mp4"
    if clip.exists():
        return clip
    at, d = case.get("freeze", (0, 0))
    picture = "testsrc2=s=1080x1920:r=30:d=20,noise=alls=8:allf=t"
    if case.get("dark"):
        picture += ",lutyuv=y=16+(val-16)*0.15"
    if case.get("still") == "noise":
        picture = "testsrc2=s=1080x1920:r=30:d=20,loop=loop=-1:size=1,trim=duration=20,noise=alls=8:allf=t"
    if case.get("still") == "box":  # about a hundredth of the picture
        picture = "testsrc2=s=1080x1920:r=30:d=20,loop=loop=-1:size=1,trim=duration=20[a];color=white:s=150x150:r=30:d=20[b];[a][b]overlay=x=100+200*t/20*mod(floor(t*3)\\,5):y=300"
    if d:
        picture += f",loop=loop={round(d * 30) - 1}:size=1:start={round(at * 30)},trim=duration=20"
    if "black" in case:
        at, d = case["black"]
        picture += f",drawbox=color=black:t=fill:enable=gte(t\\,{at - 0.01})*lt(t\\,{at + d - 0.01})"
    at, d = case.get("silence", (99, 0))
    gain = case.get("volume", -20) + 21.07  # the mean volume of the sine of ffmpeg
    sound = f"sine=f=440:d=20:r=48000,volume={gain}dB,volume=0:enable=between(t\\,{at}\\,{at + d})"
    made = call(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", picture + "[out0]", "-f", "lavfi", "-i", sound, "-threads", "4",
                 "-c:v", "libx264", "-preset", "veryfast", "-b:v", "6M", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", "-t", "20", str(raw)])
    subtitles(folder / "drawn.ass")
    shutil.copyfile(FONT, folder / FONT.name)
    last = f",scale={case['size']}" if "size" in case else ""
    made2 = call(["ffmpeg", "-v", "error", "-y", "-i", raw.name, "-vf", f"ass=drawn.ass:fontsdir=.{last}", "-r", str(case.get("rate", 30)), "-threads", "4",
                  "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", "-b:a", "160k", *(["-an"] if case.get("mute") else []), clip.name], folder)
    if made.returncode or made2.returncode:
        raise SystemExit(f"{name}: {made.stderr}{made2.stderr}")
    raw.unlink()
    data = clip.read_bytes()
    if case.get("cut"):
        clip.write_bytes(data[: len(data) * 2 // 3])
    if case.get("hole"):
        clip.write_bytes(data[: len(data) // 2] + bytes(200_000) + data[len(data) // 2 + 200_000:])
    return clip


# ── Counting ─────────────────────────────────────────────────────────
def findings(m: dict, rule: dict, freeze: str = "f60", silence: str = "s70") -> set[str]:
    found = {"file"} if m["file"] else set()
    if "black" in m:
        found |= {key for key, value in (("black", m["black"]), ("freeze", m[freeze]), ("silence", m[silence])) if longest(value) >= rule[key] - EPS}
        if m["volume"] is not None and m["volume"] < rule["volume"]:
            found.add("volume")
    if max(m.get("cuts", [0])) > rule["word"]:
        found.add("word")
    if m.get("width", 0) > LINE + 0.5:
        found.add("width")
    return found


def load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}


def store(path: Path, what: object) -> None:
    part = path.with_suffix(".part")
    part.write_text(json.dumps(what, ensure_ascii=False, indent=1), encoding="utf-8")
    part.replace(path)


def run(out: Path) -> None:
    results = load(out / "results.json")
    for c in load(out / "list.json"):
        if c["id"] in results:
            continue
        m = measure(Path(c["clip"]), c["end"] - c["start"])
        words = [[w["s"], w["e"]] for line in Path(c["transcript"]).read_text(encoding="utf-8").splitlines() for w in json.loads(line)["words"]]
        m["cuts"] = [cut_word(words, c["start"]), cut_word(words, c["end"])]
        if Path(c["subs"]).exists():
            m["width"] = widest(Path(c["subs"]).read_text(encoding="utf-8"))
            m["box"] = drawn_box(Path(c["subs"]), c["end"] - c["start"], out / "box")
        results[c["id"]] = m
        store(out / "results.json", results)
        print(len(results), flush=True)
    for name, case in cases().items():
        for key, band in ((f"drawn: {name}", True), (f"bare: {name}", False)):
            if key not in results:
                results[key] = measure(draw(name, case, out / "drawn"), case.get("length", 20), band)
                store(out / "results.json", results)
                print(key, flush=True)


def report(out: Path) -> list[str]:
    results, clips = load(out / "results.json"), load(out / "list.json")
    good, other = ([results[c["id"]] for c in clips if c["ok"] is ok] for ok in (True, False))
    lines = [f"clips: good {len(good)}, others {len(other)}, recordings {len({c['recording'] for c in clips})}, "
             f"list {hashlib.sha256(json.dumps([c['id'] for c in clips]).encode()).hexdigest()[:16]}"]
    for name, group in (("good", good), ("others", other)):
        bad = [(n, sorted(findings(m, RULE))) for n, m in enumerate(group, 1) if findings(m, RULE)]
        lines.append(f"{name}: rejected {len(bad)} of {len(group)} {bad}")
    lines.append("drawn: name | wanted | found | found without hiding the subtitles")
    for name, case in cases().items():
        found, bare = (findings(results[f"{kind}: {name}"], RULE) for kind in ("drawn", "bare"))
        lines.append(f"  {'ok ' if found == case['want'] else 'NOT'} {name} | {sorted(case['want'])} | {sorted(found)} | {sorted(bare)}"
                     f"{' | errors of decoding' if results[f'drawn: {name}'].get('decode_errors') else ''}")
    for key, field in (("black", "black"), ("freeze", "f60"), ("freeze", "f50"), ("silence", "s70"), ("silence", "s60"), ("silence", "s50")):
        lines.append(f"{key} ({field}): " + ", ".join(
            f"{t} s -> good {sum(longest(m.get(field, [])) >= t - EPS for m in good)}, others {sum(longest(m.get(field, [])) >= t - EPS for m in other)}" for t in GRID[key])
            + f"; longest in good {sorted((round(longest(m.get(field, [])), 2) for m in good), reverse=True)[:5]}")
    lines.append("volume: " + ", ".join(f"{t} dB -> good {sum(m['volume'] < t for m in good)}, others {sum(m['volume'] < t for m in other)}" for t in GRID["volume"])
                 + f"; quietest good {sorted(m['volume'] for m in good)[:5]}")
    lines.append("word: " + ", ".join(f"{t} s -> good {sum(max(m['cuts']) > t for m in good)}, others {sum(max(m['cuts']) > t for m in other)}" for t in GRID["word"])
                 + f"; deepest in good {sorted((round(max(m['cuts']), 2) for m in good), reverse=True)[:5]}")
    wide = [m for m in good + other if "width" in m]
    boxes = [m["box"] for m in wide if m["box"]]
    lines.append(f"subtitles of {len(wide)} clips: widest by advances {max(m['width'] for m in wide):.1f} of {LINE}; really drawn from {min(b[0] for b in boxes)} "
                 f"to {max(b[1] for b in boxes)}, bottom {max(b[2] for b in boxes)} (limits 120, 960, 1260)")
    lines.append(f"clips with errors of decoding: {sum(m.get('decode_errors', True) for m in good + other)}")
    return lines


LEVELS = [60, 55, 50, 45, 40]
JOIN = 0.1  # a keyframe redraws a standing picture a little better: one freeze falls into pieces that touch


def joined(found: list[list[float]]) -> list[list[float]]:
    whole: list[list[float]] = []
    for a, b in found:
        if whole and a - whole[-1][1] <= JOIN:
            whole[-1][1] = b
        else:
            whole.append([a, b])
    return whole


def tune(out: Path) -> list[str]:
    """After the run: why freezes are missed. Looks for a new number on the same clips, so it proves nothing about it."""
    results = load(out / "tune.json")
    clips = [c for c in load(out / "list.json") if c["ok"]]
    todo = {c["id"]: (Path(c["clip"]), c["end"] - c["start"]) for c in clips}
    todo |= {f"drawn: {name}": (out / "drawn" / f"{n:02}.mp4", 20) for n, name in enumerate(cases()) if "freeze" in name or "still" in name}
    for n, c in enumerate({c["recording"]: c for c in reversed(clips)}.values()):  # a real picture stopped for 12 s, one clip of a recording
        stopped = out / "drawn" / f"stopped{n}.mp4"
        if not stopped.exists():
            raw = stopped.with_suffix(".raw.mp4")
            graph = "trim=duration=10,setpts=PTS-STARTPTS,loop=loop=359:size=1:start=150,trim=duration=20"
            for args in (["-i", c["clip"], "-vf", graph, "-b:v", "6M", str(raw)], ["-i", str(raw), "-crf", "20", str(stopped)]):
                if (got := call(["ffmpeg", "-v", "error", "-y", *args[:-1], "-an", "-threads", "4", "-c:v", "libx264", "-preset", "veryfast", args[-1]])).returncode:
                    raise SystemExit(got.stderr)
            raw.unlink()
        todo[f"stopped for 12 s: {n}"] = (stopped, 20)
    for key, (clip, seconds) in todo.items():
        if key not in results:
            log = call(["ffmpeg", "-hide_banner", "-nostats", "-nostdin", "-threads", "4", "-i", str(clip), "-an", "-vf",
                        f"drawbox=x=0:y={BAND[0]}:w=iw:h={BAND[1]}:color=black:t=fill," + ",".join(f"freezedetect@f{v}=n=-{v}dB:d=0.5" for v in LEVELS),
                        "-f", "null", "-"]).stderr
            results[key] = {str(v): spans(log, f"freezedetect@f{v}", "freeze_start", "freeze_end", seconds) for v in LEVELS}
            store(out / "tune.json", results)
    lines = []
    for how, change in (("as is", lambda found: found), ("joined", joined)):
        lines.append(f"{how}: longest freeze at {', '.join(f'-{v} dB' for v in LEVELS)}")
        lines += [f"  {key}: " + ", ".join(f"{longest(change(m[str(v)])):.1f}" for v in LEVELS) for key, m in results.items() if ":" in key]
        for v in LEVELS:
            top = sorted((round(longest(change(results[c["id"]][str(v)])), 1) for c in clips), reverse=True)
            lines.append(f"  good clips, -{v} dB: {', '.join(f'{t} s -> {sum(x >= t - EPS for x in top)}' for t in (5, 7, 10, 15, 20))}; longest {top[:5]}")
    return lines


def selftest(out: Path) -> None:
    log = ("[freezedetect@f60 @ 0x1] lavfi.freezedetect.freeze_start: 1.5\n[freezedetect@f50 @ 0x2] lavfi.freezedetect.freeze_start: 9\n"
           "[freezedetect@f60 @ 0x1] lavfi.freezedetect.freeze_end: 4\n[freezedetect@f60 @ 0x1] lavfi.freezedetect.freeze_start: 15\n")
    assert spans(log, "freezedetect@f60", "freeze_start", "freeze_end", 20) == [[1.5, 4.0], [15.0, 20]]
    assert spans("[blackdetect@b @ 0x1] black_start:1 black_end:3.5 black_duration:2.5", "blackdetect@b", "black_start", "black_end", 20) == [[1.0, 3.5]]
    assert joined([[1, 2], [2.05, 4], [5, 6]]) == [[1, 4], [5, 6]]
    # TECH-5: inside, at the edge, in a pause
    assert abs(cut_word([[1, 2], [3, 4]], 1.25) - 0.25) < 1e-9 and cut_word([[1, 2], [3, 4]], 2) == 0 and cut_word([[1, 2], [3, 4]], 2.5) == 0
    clean = {"file": "", "black": [], "f60": [], "s70": [], "volume": -20.0}
    assert findings(clean, RULE) == set()
    assert findings({**clean, "cuts": [0, 0.15]}, RULE) == set() and findings({**clean, "cuts": [0, 0.16]}, RULE) == {"word"}
    assert findings({**clean, "width": LINE}, RULE) == set() and findings({**clean, "width": LINE + 1}, RULE) == {"width"}
    rows = [{"id": str(n), "recording": "r", "order": n, "start": s, "end": e} for n, (s, e) in enumerate([(0, 50), (10, 50), (49, 90)])]
    assert [c["id"] for c in sorted(one_per_moment(rows), key=lambda c: c["id"])] == ["1", "2"]
    # the width by advances against what ffmpeg really draws, a line that fits and one that does not
    for text, fits in (("ШИРОКАЯ СТРО", True), ("ШИРОКАЯ СТРОКА ЗДЕСЬ", False)):
        out.mkdir(parents=True, exist_ok=True)
        subtitles(out / "line.ass", text)
        left, right, bottom = drawn_box(out / "line.ass", 1, out / "box")
        wide = widest((out / "line.ass").read_text(encoding="utf-8"))
        print(f"{text}: {wide:.1f} by advances, drawn {left}-{right}, bottom {bottom}")
        assert (wide <= LINE) is fits and (120 <= left and right <= 960) is fits
    print("selftest ok")


def main() -> None:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", choices=["selftest", "list", "drawn", "run", "report", "tune"])
    parser.add_argument("--run", action="append", default=[])
    parser.add_argument("--out", type=Path, default=ROOT / "dist" / "check_tech")
    args = parser.parse_args()
    (args.out / "drawn").mkdir(parents=True, exist_ok=True)
    if args.command == "selftest":
        selftest(args.out)
    elif args.command == "list":
        clips = one_per_moment([c for n, text in enumerate(args.run) for c in read_run(text, n, args.out)])
        store(args.out / "list.json", clips)
        print(f"good {sum(c['ok'] for c in clips)}, others {sum(not c['ok'] for c in clips)}, with subtitles {sum(Path(c['subs']).exists() for c in clips)}, "
              f"with a transcript {sum(Path(c['transcript']).exists() for c in clips)}, {sum(c['end'] - c['start'] for c in clips) / 60:.0f} min")
    elif args.command == "drawn":
        for name, case in cases().items():
            draw(name, case, args.out / "drawn")
    elif args.command == "run":
        run(args.out)
    else:
        print("\n".join((tune if args.command == "tune" else report)(args.out)))


if __name__ == "__main__":
    main()
